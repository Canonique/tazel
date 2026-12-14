// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace Progmasoft.Tazel.Cache;

/// <summary>The algorithms that sign the results of a remote cache.</summary>
internal enum SigningAlgorithm
{
    /// <summary>Ed25519 (RFC 8032).</summary>
    Ed25519,

    /// <summary>ML-DSA-65 (FIPS 204).</summary>
    MlDsa65,

    /// <summary>
    /// Ed25519 and ML-DSA-65 together: a signature is taken only when both verify, so it holds while either does.
    /// </summary>
    Ed25519MlDsa65,

    /// <summary>ML-DSA-87 (FIPS 204), the highest security category of ML-DSA.</summary>
    MlDsa87,

    /// <summary>ECDSA on NIST P-384 with SHA-384 (FIPS 186-5).</summary>
    EcdsaP384,
}

/// <summary>
/// A key of a remote cache, written as <c>algorithm:base64</c>: <c>ed25519:</c>, <c>ml-dsa-65:</c>, <c>ml-dsa-87:</c>,
/// <c>ed25519+ml-dsa-65:</c> or <c>ecdsa-p384:</c>.
/// </summary>
/// <remarks>
/// <para>
/// A public key is the raw 32 bytes for Ed25519, the 1952-byte encoded key for ML-DSA-65 and the 2592-byte one for
/// ML-DSA-87; a signing key is the 32-byte seed of any of them. A key of <c>ed25519+ml-dsa-65</c> is the Ed25519 key
/// followed by the ML-DSA-65 key, and its signature the 64-byte Ed25519 signature followed by the ML-DSA-65 signature.
/// Each half signs the message after <see cref="HybridLabel"/>, so neither half is a valid signature of the message
/// alone, and a hybrid signature cannot be cut down to one of its algorithms. These come from BouncyCastle, the same on
/// every host.
/// </para>
/// <para>
/// An <c>ecdsa-p384</c> public key is a DER SubjectPublicKeyInfo and its signing key an unencrypted DER PKCS#8
/// PrivateKeyInfo, both of the named curve P-384 and nothing after the DER; its signature is the 96-byte IEEE P1363
/// form, r then s, of an ECDSA signature over the SHA-384 of the message. ECDSA comes from the .NET base class library.
/// </para>
/// <para>
/// RSA-4096 keys (<c>rsa-4096:</c>, Tazel 0.2.0 to 0.5.0) are refused, and ECDSA on P-256 is not taken: the post-quantum
/// move of December 2026 keeps only algorithms that hold, or that come with ML-DSA.
/// </para>
/// </remarks>
internal sealed class CacheKey
{
    /// <summary>What both halves of an <c>ed25519+ml-dsa-65</c> signature sign before the message.</summary>
    public static readonly byte[] HybridLabel = Encoding.ASCII.GetBytes("tazel cache signature ed25519+ml-dsa-65\0");

    /// <summary>The names keys and signatures may start with, as errors list them.</summary>
    public const string Names = "ed25519:, ml-dsa-65:, ml-dsa-87:, ed25519+ml-dsa-65: or ecdsa-p384:";

    private const string RemovedRsa = "rsa-4096";
    private const string DroppedP256 = "ecdsa-p256";
    private const string P384Oid = "1.3.132.0.34";
    private const int Ed25519KeyLength = 32;
    private const int Ed25519SignatureLength = 64;
    private const int MlDsa65PublicLength = 1952;
    private const int MlDsa87PublicLength = 2592;
    private const int P384SignatureLength = 96;
    private const int SeedLength = 32;

    private CacheKey(SigningAlgorithm algorithm, byte[] bytes, bool isSigning)
    {
        Algorithm = algorithm;
        Bytes = bytes;
        IsSigning = isSigning;
    }

    public SigningAlgorithm Algorithm { get; }

    public bool IsSigning { get; }

    private byte[] Bytes { get; }

    /// <summary>The name of <paramref name="algorithm"/> as keys and signatures write it.</summary>
    public static string NameOf(SigningAlgorithm algorithm) => algorithm switch
    {
        SigningAlgorithm.Ed25519 => "ed25519",
        SigningAlgorithm.MlDsa65 => "ml-dsa-65",
        SigningAlgorithm.MlDsa87 => "ml-dsa-87",
        SigningAlgorithm.EcdsaP384 => "ecdsa-p384",
        _ => "ed25519+ml-dsa-65",
    };

    /// <summary>The algorithm named <paramref name="name"/>, or null.</summary>
    public static SigningAlgorithm? AlgorithmNamed(string name) => name switch
    {
        "ed25519" => SigningAlgorithm.Ed25519,
        "ml-dsa-65" => SigningAlgorithm.MlDsa65,
        "ml-dsa-87" => SigningAlgorithm.MlDsa87,
        "ed25519+ml-dsa-65" => SigningAlgorithm.Ed25519MlDsa65,
        "ecdsa-p384" => SigningAlgorithm.EcdsaP384,
        _ => null,
    };

    /// <summary>Reads a public key; <paramref name="what"/> names it in an error.</summary>
    public static CacheKey ParsePublic(string text, string what) => Parse(text, what, isSigning: false);

    /// <summary>Reads a signing key; <paramref name="what"/> names it in an error.</summary>
    public static CacheKey ParseSigning(string text, string what) => Parse(text, what, isSigning: true);

    /// <summary>A new key pair of <paramref name="algorithm"/>, as text.</summary>
    public static (string PublicKey, string SigningKey) Generate(SigningAlgorithm algorithm)
    {
        var name = NameOf(algorithm) + ":";
        var (publicKey, signingKey) = algorithm switch
        {
            SigningAlgorithm.Ed25519 => GenerateEd25519(),
            SigningAlgorithm.MlDsa65 => GenerateMlDsa(MLDsaParameters.ml_dsa_65),
            SigningAlgorithm.MlDsa87 => GenerateMlDsa(MLDsaParameters.ml_dsa_87),
            SigningAlgorithm.EcdsaP384 => GenerateP384(),
            _ => Concatenate(GenerateEd25519(), GenerateMlDsa(MLDsaParameters.ml_dsa_65)),
        };
        return (name + Convert.ToBase64String(publicKey), name + Convert.ToBase64String(signingKey));
    }

    /// <summary>The signature of <paramref name="message"/>; this must be a signing key.</summary>
    public byte[] Sign(byte[] message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!IsSigning)
        {
            throw new InvalidOperationException("a public key does not sign");
        }

        return Algorithm switch
        {
            SigningAlgorithm.Ed25519 => SignEd25519(Bytes, message),
            SigningAlgorithm.MlDsa65 => SignMlDsa(MLDsaParameters.ml_dsa_65, Bytes, message),
            SigningAlgorithm.MlDsa87 => SignMlDsa(MLDsaParameters.ml_dsa_87, Bytes, message),
            SigningAlgorithm.EcdsaP384 => SignP384(Bytes, message),
            _ => SignHybrid(message),
        };
    }

    /// <summary>Whether <paramref name="signature"/> is this public key's signature of <paramref name="message"/>.</summary>
    public bool Verify(byte[] message, byte[] signature)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(signature);
        return Algorithm switch
        {
            SigningAlgorithm.Ed25519 => VerifyEd25519(Bytes, message, signature),
            SigningAlgorithm.MlDsa65 => VerifyMlDsa(MLDsaParameters.ml_dsa_65, Bytes, message, signature),
            SigningAlgorithm.MlDsa87 => VerifyMlDsa(MLDsaParameters.ml_dsa_87, Bytes, message, signature),
            SigningAlgorithm.EcdsaP384 => VerifyP384(Bytes, message, signature),
            _ => VerifyHybrid(message, signature),
        };
    }

    private byte[] SignHybrid(byte[] message)
    {
        var labelled = Labelled(message);
        return [.. SignEd25519(Bytes.AsSpan(0, SeedLength).ToArray(), labelled),
            .. SignMlDsa(MLDsaParameters.ml_dsa_65, Bytes.AsSpan(SeedLength).ToArray(), labelled)];
    }

    private bool VerifyHybrid(byte[] message, byte[] signature)
    {
        if (signature.Length <= Ed25519SignatureLength)
        {
            return false;
        }

        var labelled = Labelled(message);
        // Both halves are checked, the second even when the first fails, so the time says nothing of which: each is
        // computed on its own line before they are combined.
        var classical = VerifyEd25519(Bytes.AsSpan(0, Ed25519KeyLength).ToArray(), labelled,
            signature.AsSpan(0, Ed25519SignatureLength).ToArray());
        var postQuantum = VerifyMlDsa(MLDsaParameters.ml_dsa_65, Bytes.AsSpan(Ed25519KeyLength).ToArray(), labelled,
            signature.AsSpan(Ed25519SignatureLength).ToArray());
        return classical && postQuantum;
    }

    private static (byte[] Public, byte[] Signing) GenerateEd25519()
    {
        var signing = new Ed25519PrivateKeyParameters(new SecureRandom());
        return (signing.GeneratePublicKey().GetEncoded(), signing.GetEncoded());
    }

    private static (byte[] Public, byte[] Signing) GenerateMlDsa(MLDsaParameters parameters)
    {
        var generator = new MLDsaKeyPairGenerator();
        generator.Init(new MLDsaKeyGenerationParameters(new SecureRandom(), parameters));
        var pair = generator.GenerateKeyPair();
        return (((MLDsaPublicKeyParameters)pair.Public).GetEncoded(), ((MLDsaPrivateKeyParameters)pair.Private).GetSeed());
    }

    private static (byte[] Public, byte[] Signing) GenerateP384()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        return (key.ExportSubjectPublicKeyInfo(), key.ExportPkcs8PrivateKey());
    }

    private static (byte[] Public, byte[] Signing) Concatenate((byte[] Public, byte[] Signing) first, (byte[] Public, byte[] Signing) second) =>
        ([.. first.Public, .. second.Public], [.. first.Signing, .. second.Signing]);

    private static byte[] Labelled(byte[] message) => [.. HybridLabel, .. message];

    private static byte[] SignEd25519(byte[] seed, byte[] message)
    {
        var signer = new Ed25519Signer();
        signer.Init(true, new Ed25519PrivateKeyParameters(seed));
        signer.BlockUpdate(message, 0, message.Length);
        return signer.GenerateSignature();
    }

    private static byte[] SignMlDsa(MLDsaParameters parameters, byte[] seed, byte[] message)
    {
        var signer = new MLDsaSigner(parameters, deterministic: false);
        signer.Init(true, MLDsaPrivateKeyParameters.FromSeed(parameters, seed));
        signer.BlockUpdate(message, 0, message.Length);
        return signer.GenerateSignature();
    }

    private static byte[] SignP384(byte[] pkcs8, byte[] message)
    {
        using var key = ImportP384(pkcs8, isSigning: true)!;
        return key.SignData(message, HashAlgorithmName.SHA384, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    private static bool VerifyEd25519(byte[] key, byte[] message, byte[] signature)
    {
        var verifier = new Ed25519Signer();
        verifier.Init(false, new Ed25519PublicKeyParameters(key));
        verifier.BlockUpdate(message, 0, message.Length);
        return verifier.VerifySignature(signature);
    }

    private static bool VerifyMlDsa(MLDsaParameters parameters, byte[] key, byte[] message, byte[] signature)
    {
        var verifier = new MLDsaSigner(parameters, deterministic: false);
        verifier.Init(false, MLDsaPublicKeyParameters.FromEncoding(parameters, key));
        verifier.BlockUpdate(message, 0, message.Length);
        return verifier.VerifySignature(signature);
    }

    private static bool VerifyP384(byte[] spki, byte[] message, byte[] signature)
    {
        // Only the fixed-size form is a signature here; DER, or anything longer or shorter, is not.
        if (signature.Length != P384SignatureLength)
        {
            return false;
        }

        using var key = ImportP384(spki, isSigning: false)!;
        return key.VerifyData(message, signature, HashAlgorithmName.SHA384, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    /// <summary>
    /// The P-384 key of <paramref name="der"/>, a SubjectPublicKeyInfo or an unencrypted PKCS#8 PrivateKeyInfo; null when
    /// it is not one, holds bytes after its DER, or is of another curve.
    /// </summary>
    private static ECDsa? ImportP384(byte[] der, bool isSigning)
    {
        var key = ECDsa.Create();
        try
        {
            int read;
            if (isSigning)
            {
                key.ImportPkcs8PrivateKey(der, out read);
            }
            else
            {
                key.ImportSubjectPublicKeyInfo(der, out read);
            }

            if (read == der.Length && key.ExportParameters(false).Curve is { IsNamed: true, Oid.Value: P384Oid })
            {
                return key;
            }
        }
        catch (CryptographicException)
        {
            // Not a key of this form; said as null below.
        }

        key.Dispose();
        return null;
    }

    private static CacheKey Parse(string text, string what, bool isSigning)
    {
        ArgumentNullException.ThrowIfNull(text);
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon >= 0 && text[..colon] == RemovedRsa)
        {
            throw new FormatException($"{what} is an rsa-4096 key, which Tazel no longer takes; make a new pair with " +
                "tazel cache keygen (ed25519+ml-dsa-65 by default)");
        }

        if (colon >= 0 && text[..colon] == DroppedP256)
        {
            throw new FormatException($"{what} is an ecdsa-p256 key, which Tazel does not take; make a new pair with " +
                "tazel cache keygen (ed25519+ml-dsa-65 by default, or --algorithm ecdsa-p384)");
        }

        if (colon < 0 || AlgorithmNamed(text[..colon]) is not { } algorithm)
        {
            throw new FormatException($"{what} does not start with {Names}");
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(text[(colon + 1)..].Trim());
        }
        catch (FormatException ex)
        {
            throw new FormatException($"{what} is not base64 after {text[..colon]}:", ex);
        }

        if (!HasShapeOf(algorithm, bytes, isSigning))
        {
            throw new FormatException($"{what} is not a {(isSigning ? "signing" : "public")} key of {text[..colon]}");
        }

        return new CacheKey(algorithm, bytes, isSigning);
    }

    /// <summary>Whether <paramref name="bytes"/> are a key of <paramref name="algorithm"/>: its length, or its DER.</summary>
    private static bool HasShapeOf(SigningAlgorithm algorithm, byte[] bytes, bool isSigning)
    {
        if (algorithm == SigningAlgorithm.EcdsaP384)
        {
            using var key = ImportP384(bytes, isSigning);
            return key is not null;
        }

        return bytes.Length == LengthOf(algorithm, isSigning);
    }

    /// <summary>The length of a key of <paramref name="algorithm"/>, which is not ECDSA.</summary>
    private static int LengthOf(SigningAlgorithm algorithm, bool isSigning) => (algorithm, isSigning) switch
    {
        (SigningAlgorithm.Ed25519MlDsa65, true) => 2 * SeedLength,
        (_, true) => SeedLength,
        (SigningAlgorithm.Ed25519, false) => Ed25519KeyLength,
        (SigningAlgorithm.MlDsa65, false) => MlDsa65PublicLength,
        (SigningAlgorithm.MlDsa87, false) => MlDsa87PublicLength,
        _ => Ed25519KeyLength + MlDsa65PublicLength,
    };
}
