<!-- SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: MIT -->

# Ferme de Compilation

The Ferme de Compilation is Tazel's own remote cache server. It keeps the results of actions for other machines and
serves them over the Remote Execution API v2, to Tazel and to other clients of that API. It runs no actions yet.

```text
tazel ferme token create ci --scopes cache-read,cache-write   # prints the token, once
tazel ferme serve --listen grpcs://0.0.0.0:8980 --certificate ferme.pem --certificate-key ferme.key
```

A module uses it like any REAPI cache ([Remote cache](remote-cache.md)):

```cs
cache = Cache.Define(new() {
    Remote = Remote.From("grpcs://cache.example.com:8980", new() {
        Write = Environment.GetEnvironmentVariable("CI") == "true",
        Token = Environment.GetEnvironmentVariable("TAZEL_CACHE_TOKEN")
    })
});
```

The server is a program of its own, `tazel-ferme`, which comes with Tazel and which `tazel ferme` starts. It needs the
ASP.NET Core runtime 10; the rest of Tazel does not. It stops with Ctrl+C, or when the `tazel` that started it ends.

## Settings

Settings stand in `$TAZEL_HOME/User/ferme_options.txt`, or in the file `--options-file` names. The file is written like
`tazel_options.txt`, and each setting is also an option of the command line, which wins:

```text
# The Ferme de Compilation of this machine.
listen: "grpcs://0.0.0.0:8980";
certificate: "ferme.pem";        # relative to the file it stands in
certificate-key: "ferme.key";

directory: "/srv/ferme";
max-size: 200G;

anonymous: cache-read;
```

| Setting | Meaning | Default |
| --- | --- | --- |
| `listen` | where it listens: `grpcs://<IP>:<port>`, `grpc+unix:///<path>` or `grpc://<IP>:<port>`; `0.0.0.0` and `[::]` are every address | none; it has to be given |
| `certificate`, `certificate-key` | PEM files, for `grpcs://`; the first also holds the certificates between it and the root | none |
| `directory` | where blobs, results and tokens are | `$TAZEL_HOME/Ferme` |
| `max-size` | the most it holds, such as `500M`, `20G` or `1T` | `10G` |
| `max-blob-size` | the largest file it takes | `4G`, or `max-size` when that is less |
| `anonymous` | what a client without a token may do: `none`, `cache-read` or `"cache-read,cache-write"` | `none` |
| `instance` | the instance name clients have to give (`Instance` in `MODULE.csx`) | none |

- A value with other signs than letters, digits, `-` and `_` goes in quotes.
- A `ferme_options.txt` in the directory of a project is not read: a project does not decide how a machine serves.
- A new certificate is read when the server starts again.

## Who may do what

- **Tokens** have the scopes `cache-read` and `cache-write`. One with `cache-write` alone can store, and ask what is
  missing, but reads no file and no result. `tazel ferme token create <name>` prints a new one; the Ferme
  keeps its SHA-256 only. `tazel ferme token list` shows names, scopes and times, and `tazel ferme token revoke <name>`
  stops one at once, while the server runs. These commands take `--directory` and `--options-file`, as `serve` does.
- **`grpcs://`** is TLS. Use it wherever others share the network.
- **`grpc+unix://`** is a socket only your own user can open.
- **`grpc://`** has no TLS, so clients send no token there, and `anonymous` has to say what everybody on that network may
  do. Whoever may write decides what the others link: let everybody write only where you trust everybody, or sign the
  results ([Signed results](remote-cache.md#signed-results)).

## Compression

Tazel sends and fetches blobs too large for a batch zstd-compressed (`compressed-blobs/zstd/` of the Remote Execution
API), unless `--noremote-cache-compression` is given, and other clients may too. Batches travel as they are, and the
Ferme keeps every blob as it is, so `max-size` counts uncompressed bytes.

- A blob is compressed anew each time it is read, at zstd level 1, which takes about 2 MiB of memory a read. 128 such
  reads go on at once, and others wait their turn. One whose client takes nothing for a minute ends.
- An upload is decompressed as it comes. It takes a window of 8 MiB, or for a larger blob its size rounded up to a power
  of two, at most 128 MiB, and all uploads together take at most 512 MiB. Others wait their turn, each holding the 6 MiB
  at most that its client sent ahead. They may ask for 2 GiB of windows between them, which is 256 uploads of small
  blobs and about 1.5 GiB held; one more is refused with `RESOURCE_EXHAUSTED`, and so is one that waited for 5 minutes.
- An upload, compressed or not, ends when nothing comes for a minute, or when less than 16 KiB a second come over a
  longer time.
- A compressed read takes no `read_limit`. An upload that breaks off begins anew, compressed or not.

## What it keeps

- A file has its name, its SHA-256, only once all of it came and was checked. A wrong or broken-off upload leaves nothing.
- A result is given out only while every file it names is there, and its files go no earlier than the result.
- What was not used for longest goes first when `max-size` is reached. Every file and every result counts 4 KiB beside its
  bytes.
- A file is checked against its SHA-256 when it is read whole. One that was damaged on the disk is dropped, so that a
  client sends it again.
- One server uses a directory at a time.
- The server logs no addresses of clients.
