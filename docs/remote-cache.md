<!-- SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com> -->
<!-- SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: CC-BY-4.0 AND 0BSD -->

# Remote cache

A remote cache keeps the outputs of actions so that another machine, or another checkout on the same one, takes them
instead of running the compiler again. Tazel speaks Bazel's HTTP caching protocol, so a cache such as
[bazel-remote](https://github.com/buchgr/bazel-remote) serves it.

```cs
using System;

cache = Cache.Define(new() {
    Remote = Remote.From("https://cache.example.com", new() {
        Read = true,                                              // default: true
        Write = Environment.GetEnvironmentVariable("CI") == "true", // default: false
        Token = Environment.GetEnvironmentVariable("TAZEL_CACHE_TOKEN")
    })
});
```

- The URL is `https`; `http` only for a cache on this machine (`localhost`, `127.0.0.1`, `[::1]`).
- `Token` goes in the `Authorization` header. One that starts with the word `Basic` or `Bearer` and a space is sent as
  it is, so a cache behind HTTP basic authentication takes `Basic`, a space, and the base64 of `user:password`; any
  other token is sent after `Bearer` and a space.
- `Read` takes results from the cache before an action runs; `Write` gives it the results of actions that ran here.
  A machine that only reads, such as a pull request build, never writes.

Tazel has a cache server of its own, the [Ferme de Compilation](ferme.md), for a `grpcs://` address.

## S3 and Redis

Tazel also keeps a remote cache in an S3 bucket or on a Redis server itself, with no proxy between. Results are signed
and sealed exactly as over HTTP, and every content read is checked against its SHA-256.

```cs
Remote = Remote.From("s3://build-cache/team-a", new() {          // bucket, then an optional prefix
    Region = "eu-central-1",                                     // default: the AWS chain's
    Endpoint = "https://minio.example.com",                      // only for an S3-compatible store
    Write = true, SigningKey = "...", PublicKey = "..."
})

Remote = Remote.From("rediss://cache.example.com:6380", new() {
    Token = Environment.GetEnvironmentVariable("REDIS_PASSWORD"), // the password; rediss:// only
    TimeToLive = TimeSpan.FromDays(7),                           // default: as long as Redis keeps it
    MaxBlobSize = 8L.Mebibytes()                                 // default: 4 MiB
})
```

- **S3:** objects `<prefix>/ac/<key>` and `<prefix>/cas/<sha256>`, as in the HTTP cache. Credentials come from the
  standard AWS chain (environment variables, the profile, the instance role), never from MODULE.csx, which takes no
  `Token` for `s3://`. `Endpoint` names an S3-compatible store such as MinIO, Cloudflare R2 or the interoperability
  endpoint of Google Cloud Storage, over `https://` (`http://` only on this machine); the bucket then goes in the path.
- **Redis:** keys `ac:<key>` and `cas:<sha256>`. `rediss://` speaks TLS and takes `Token` as the password;
  `redis://` has no TLS, takes no `Token`, and the build warns that it belongs on a network you trust. Redis keeps
  everything in memory, so a blob larger than `MaxBlobSize` is not stored, and the build says so once.
- `--remote-cache` takes `s3://`, `redis://` and `rediss://` too.

## What is shared

An action's key is the SHA-256 of what decides its outputs on any machine: the platform Tazel runs on, the command
line, the version of the programs that make them (compiler, archiver and linker, by file and `--version`), its environment without `HOME`, `TMPDIR`, `TMP` and `TEMP`, and the path and
digest of each input it declares. The directory the module is in is not part of it: the commands of Tazel name files
relative to the module, so two checkouts share their results.

Under that key the cache keeps an `ActionResult` of the Remote Execution API, at `/ac/<key>`, with each output and
the depfile at `/cas/<sha256>`. The headers a compiler finds by itself are known only after it ran; Tazel stores
them, each with its digest, as one more file of the result. A result is taken only when every one of those headers
has here the digest it had where it was made, so a header that differs makes the action run.

Each file is checked against its SHA-256 and its size before it is put in place, and a result that would write
outside the module is refused. Steps of plugins run in `tazel-plugin-host` and are never taken
from the cache.

## When the cache is not there

A cache that cannot be reached, or answers with an error, is said once as a warning, and the build goes on without
it. A build never fails because of its remote cache.

## Signed results

Without keys, whoever may write to the cache decides what readers take. With keys, readers take only what the holder
of the signing key wrote:

```text
tazel cache keygen                      # ed25519+ml-dsa-65: both must verify
tazel cache keygen --algorithm=ml-dsa   # ML-DSA-65 alone, FIPS 204
tazel cache keygen --algorithm=ed25519  # Ed25519 alone
```

```cs
using System;

cache = Cache.Define(new() {
    Remote = Remote.From("https://cache.example.com", new() {
        Write = Environment.GetEnvironmentVariable("CI") == "true",
        Token = Environment.GetEnvironmentVariable("TAZEL_CACHE_TOKEN"),
        PublicKey = "ed25519+ml-dsa-65:…",                                // every reader
        SigningKey = Environment.GetEnvironmentVariable("TAZEL_CACHE_SIGNING_KEY")   // the writers only
    })
});
```

- A key says its algorithm: `ed25519:`, `ml-dsa-65:` or `ed25519+ml-dsa-65:`, then the key in base64. Nothing else
  chooses it. A key Tazel cannot read stops the build with `error[E0505]`.
- `ed25519+ml-dsa-65`, the default of `tazel cache keygen`, signs with both algorithms. A result is taken only when
  both signatures verify, so it stays safe while either algorithm holds:
  - Ed25519 if ML-DSA-65 were broken;
  - ML-DSA-65 against an attack on elliptic curves or a quantum computer.

  Both halves sign the message after a fixed label, so neither half is a signature of the message on its own.
- `rsa-4096:` keys (Tazel 0.2.0 to 0.5.0) are no longer taken; make a new pair.
- With a `SigningKey`, each result written gets one more file, its signature record: the algorithm and the signature
  of the action's key and of the result's other files. Ed25519 and ML-DSA-65 come from BouncyCastle, the same on
  every host.
- With a `PublicKey`, a result is taken only when its record names the algorithm of that key and the key verifies
  its signature. An unsigned result, one signed by another key, and one signed with another algorithm are not taken;
  that is said once as a warning, and the actions run here.
- `PublicKey` takes several keys while a new one takes the place of the old. Give every reader both, then sign with the new one,
  and take the old one out when its results are no longer needed:

  ```cs
  PublicKey = ["ed25519+ml-dsa-65:<new>", "ed25519+ml-dsa-65:<old>"],
  ```

- Writing with a `PublicKey` and no `SigningKey` is said as a warning: no reader that trusts the key takes what such a
  build writes.

The public key belongs in `MODULE.csx`. Keep the signing key as a secret of the machines that write, such as the CI of
the default branch.

## Sealed results

Signing says who wrote a result; it does not hide it. With sealing keys, the cache, and anyone between it and you, see
only ciphertext:

```text
tazel cache keygen --algorithm=ml-kem-768   # prints an EncryptionKey and a DecryptionKey
```

```cs
Remote = Remote.From("https://cache.example.com", new() {
    Write = Environment.GetEnvironmentVariable("CI") == "true",
    EncryptionKey = "ml-kem-768:…",                                              // the writers
    DecryptionKey = Environment.GetEnvironmentVariable("TAZEL_CACHE_DECRYPTION_KEY") // the readers only
})
```

- A writer with an `EncryptionKey` gives each result a secret of its own:
  - it encapsulates a fresh ML-KEM-768 (FIPS 203) secret to the key;
  - it derives an AES-256 key from that secret with HKDF-SHA-256, bound to the action's key;
  - it seals every file of the result with AES-256-GCM, in chunks of 64 KiB;
  - it stores the encapsulation as one more file of the result.
- A chunk is bound to its file, its place in the file and the end of the file. A sealed file therefore cannot be
  changed, cut short, reordered, or passed off as another file of the result.
- A reader with a `DecryptionKey` takes only results sealed for it; a reader without one takes no sealed result. Either
  way, a result it cannot open is said once as a warning, and the actions run here. `DecryptionKey` takes several keys as
  `PublicKey` does; a result says for which pair it was sealed.
- The cache still sees the paths of the files and their exact sizes. It does not see their content, nor
  the inputs the compiler found by itself.
- Signing and sealing go together. A signature covers the encapsulation and the sealed files, so a reader who trusts
  the `PublicKey` knows who sealed what it opens.
- Sealed files are new each time, so the cache keeps a copy per result and does not share identical files across
  results.
- `tazel cache validate --remote` checks that the DecryptionKey opens what the EncryptionKey seals.
- Sealing does not depend on the transport. A cache read without TLS still shows only ciphertext, with the paths,
  the sizes and the action keys in the clear; for those to stay private too, read over TLS or SSH.

The EncryptionKey may be public; the DecryptionKey is the secret of every machine that reads.
