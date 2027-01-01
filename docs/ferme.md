<!-- SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: CC-BY-4.0 AND 0BSD -->

# Ferme de Compilation

The Ferme de Compilation is Tazel's own server for remote caching and execution. It keeps the results of actions for
other machines, and with [workers](#workers) it has actions run. It speaks the Remote Execution API v2, with Tazel and
with other clients of that API.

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

Unified settings stand in `$TAZEL_HOME/User/ferme_settings.txt` (INI syntax, replacing legacy `ferme_options.txt` and `ferme_worker_options.txt`). No other file takes its place: a second Ferme on a machine has a `TAZEL_HOME` of its own. Manage them with `tazel ferme settings validate|what-is|get|edit|delete`:

```ini
[Ferme]
Listen=grpcs://0.0.0.0:8980
Instance=team-a
Execution=True

[Ferme.TLS]
Certificate=ferme.pem
CertificateKey=ferme.key

[Ferme.Anonymous]
CacheRead=True
CacheWrite=False

[Ferme.Storage]
Directory=/srv/ferme
MaxSize=200G

[Worker]
# Omit Ferme and TokenFile when combined with [Ferme] to start an internal worker automatically.
Slots=Auto

[Worker.MicroVM]
Memory=2048M
CPUs=1
```

Legacy `ferme_options.txt` and `ferme_worker_options.txt` remain readable until Tazel 1.0.0. Each setting is also an option of the command line, which wins:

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
| `execution` | `true` has actions run by [workers](#workers) | `false` |

- A value with other signs than letters, digits, `-` and `_` goes in quotes.
- A `ferme_options.txt` in the directory of a project is not read: a project does not decide how a machine serves.
- A new certificate is read when the server starts again.

## Who may do what

- **Tokens** have the scopes `cache-read`, `cache-write`, `execute` and `worker`. The last two are for
  [execution](#workers). One with `cache-write` alone can store, and ask what is
  missing, but reads no file and no result. `tazel ferme token create <name>` prints a new one; the Ferme
  keeps its SHA-256 only. `tazel ferme token list` shows names, scopes and times, and `tazel ferme token revoke <name>`
  stops one at once, while the server runs. A worker that is connected with it gets no more leases, and its results are not taken.
  These commands take `--directory`, as `serve` does.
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

## Workers

With `execution: true`, clients whose token has the scope `execute` may have actions run. A worker is another machine, or
the same one, that runs them:

```text
tazel ferme token create builder1 --scopes worker      # at the Ferme; put the token in a file on the worker
tazel ferme worker --server grpcs://ferme.example.com:8980 --token-file /etc/tazel/worker-token
```

A worker needs x86_64 Linux and what [the MicroVM needs](microvm.md#what-it-needs): KVM, virtiofsd and the image of the
guest. It connects to the Ferme, so it needs no open port.

Tazel sends an action to a Ferme, or to another executor of `Execution.Remote`, when its program is one of its inputs or
comes from a [toolchain archive](project-files.md#toolchains). Actions that run a compiler of this machine, or name
another of its paths, stay here; `--remote-required` says which they are. Other clients of the API decide for themselves.

A toolchain archive goes with the actions that use it:

- Its files are inputs below `.tazel-toolchains/<sha256>/`, and the command names them there. It is uploaded once; after
  that a command only asks whether the server still has it.
- What the archive does not bring, such as the headers and libraries of the C library, comes from the worker's `/usr`. Give
  the toolchain a `Sysroot` in an archive to have the same ones everywhere. A compilation that read headers of the worker
  is kept by the Ferme that ran it, and not given to the module's remote cache.
- A worker lays the archive out once and gives it to every action read-only, so only the first action waits for it. An
  action that writes into its toolchain fails.
- The archives laid out take at most half of the worker's `max-size`, with 4 KiB for each of their files; those not used
  for longest go first. One larger than that is copied for each action, which takes longer than a small compilation. So
  give the worker a `max-size` of more than twice what the archive has unpacked, and take an archive without the parts a
  build does not need.
- A worker that starts lays them out anew, from the files it kept.

- **Every action has a MicroVM of its own**, started for it and gone after it. The command has no network. Of the machine
  it sees `/usr`, read-only, and its own directory, at `/tazel-action` on every worker. So the compilers of an action are
  those of the worker, unless they are among its inputs: give all workers the same ones, or tell them apart with
  `properties`.
- **Its inputs are copies**, checked against their SHA-256 each time. Whatever a command does to them, the next action
  gets them as they were. Toolchain archives are the exception: their files are checked when they are laid out, and the
  MicroVM can only read them.
- **Its outputs are read once nothing runs any more**, and no link is followed. A link out of the action's directory, a
  device or a pipe in the place of an output fails the action.
- **It has limits**: the memory and processors below, 64 GiB of inputs and of outputs, 64 MiB printed to each of
  standard output and standard error, and its timeout. Kept inputs go when the disk has less than `min-free` left; when
  that is not enough, the actions stop, and the Ferme tries another worker.

A worker that is told to stop with SIGTERM, as `systemctl stop` does, takes nothing new and has a minute to finish. After
Ctrl+C, or when a worker or its connection breaks, the Ferme gives its actions to others.

Its settings stand in `$TAZEL_HOME/User/ferme_worker_options.txt`, written like those of the server:

| Setting | Meaning | Default |
| --- | --- | --- |
| `server` | the Ferme: `grpcs://<host>:<port>` or `grpc+unix:///<path>` | none; it has to be given |
| `token-file` | the file with the token; not one everybody on the machine may read (a group may, for a service of its own) | none; it has to be given |
| `instance` | the instance name of the Ferme | none |
| `name` | what the worker is called; it stands in the results it makes | the name of the machine |
| `slots` | how many actions run at once | as many as fit, with a quarter of the memory left over |
| `microvm-memory`, `microvm-cpus` | what each action gets, in MiB and processors | `2048`, `1` |
| `properties` | what it offers besides `OSFamily=linux` and `ISA=x86-64`, such as `"gcc=16,pool=large"` | none |
| `directory` | where inputs are kept and actions run | `$TAZEL_HOME/FermeWorker` |
| `max-size` | how much of the inputs it keeps between actions, toolchains that are laid out included | `10G` |
| `min-free` | the space actions leave on the disk | `1G` |

Whoever has the scope `execute` may use the workers' processors for anything, and whoever has the scope `worker` decides
what the results are. Give the second only to machines you run yourself.
