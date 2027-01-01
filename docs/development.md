<!-- SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com> -->
<!-- SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: CC-BY-4.0 AND 0BSD -->

# Development

Tazel needs the .NET 10 SDK; `global.json` holds it to a 10.0 SDK and runs tests on Microsoft.Testing.Platform.

```text
dotnet build Tazel.slnx
dotnet test --solution Tazel.slnx
dotnet test --solution Tazel.slnx --coverlet --coverlet-output-format cobertura
dotnet run --project src/Canonique.Tazel -- build //... (in a module)
```

Every warning of the compiler and of the .NET analyzers is an error. Packages and their versions are in
`Directory.Packages.props`; the tools (SharpFuzz, DocFX) are in `dotnet-tools.json`, restored by `dotnet tool restore`.

On Linux and macOS, `dotnet publish src/Canonique.Tazel -r <rid>` also compiles the client in C (`src/Canonique.Tazel.Client`)
with `cc`, puts it in the place of `tazel` and calls the .NET program `tazel-net`. `-p:TazelClientCompiler="clang --target=aarch64-linux-musl -fuse-ld=lld -static"` takes another compiler, which another platform needs, and `-p:TazelClient=false` leaves the client out.
`dotnet build` and `dotnet run` do without it. For Windows, MSVC compiles it, and `helpers/publish-windows.ps1 -Rid win-x64 -Output <directory>` sets up its environment and publishes; the .NET program is `tazel-net.exe` there. The client follows the
[Canonique CoreC Coding Standards](https://github.com/Canonique/coding-standards); its `.clang-format` needs clang-format 23.

A top-level GNU `Makefile` is also provided as an internal helper on Linux and macOS (`make help`) to build the C11 client
incrementally (`make client`, `make client-check`, `make client-format`) and drive MSBuild/.NET tasks (`make build`, `make test`,
`make coverage`, `make publish`, `make pack`, `make docs`, `make check-translations`). `BSDmakefile` directs BSD `make` users
to run GNU Make (`gmake`).

## Tests

The tests that build with a compiler or zig run when one is on PATH and are skipped otherwise. Those of the client compile it
with `cc`, which Linux and macOS need for them.

Snapshots are kept with [Snapshooter](https://github.com/SwissLife-OSS/Snapshooter) in
`tests/Canonique.Tazel.Tests/__snapshots__/`, through `Snapshots.Match`. A snapshot that differs fails with the lines
that differ, a few lines around each, and the path of the new snapshot in `__snapshots__/__mismatch__/`; when the
change is right, move it over the stored one and commit it. A test without a stored snapshot writes one, except with
`SNAPSHOOTER_STRICT_MODE=true`, as in CI, where it fails.

## Fuzzing

The readers of what users write (`tazel_custom.txt`, `tazel_options.txt`, `tazel_envs.txt`, labels, depfiles, command lines, the `License` of a module) are fuzz
targets. With [libfuzzer-dotnet](https://github.com/Metalnem/libfuzzer-dotnet):

```text
dotnet tool restore
dotnet publish fuzz/Canonique.Tazel.Fuzz -c Release -o artifacts/fuzz
dotnet sharpfuzz artifacts/fuzz/tazel.dll
libfuzzer-dotnet --target_path=artifacts/fuzz/Canonique.Tazel.Fuzz --target_arg=custom fuzz/corpus/custom
```

A target may refuse an input with the exception of its kind; any other exception, a hang or a crash is a finding.
`fuzz/corpus/` holds the seeds.

## Benchmarks

```text
dotnet run -c Release --project benchmarks/Canonique.Tazel.Benchmarks -- --filter '*'
```

## CI

| Workflow | What it runs |
| --- | --- |
| `ci.yml` | build and tests on Ubuntu 26.04 (with Zig) and Windows Server 2025, the coverage of Linux and Windows to Codecov (`codecov.yml`: 95 %), DocFX, and whether the translations of the documentation are up to date |
| `macos.yml` | build and tests on macOS every night when `main` got commits, and whether an archive for macOS starts |
| `release.yml` | the archives of a release for Linux, Windows and macOS, all built on Linux, and the NuGet packages |
| `fuzzing.yml` | each fuzz target for one minute on a pull request and thirty minutes every night |
| `codeql.yml` | CodeQL for C# and the workflows |
| `dependency-review.yml` | the dependencies a pull request adds |
| `zizmor.yml` | the security of the workflows |

What several of them do is in `.github/actions`: `dotnet` sets up the .NET SDK, `zig` installs Zig, and `test-tools` installs what the
tests need on each system. A workflow takes one with `uses: $/.github/actions/<name>`, at its own commit.

Renovate proposes updates of the NuGet packages, the tools and the actions once a week, a week after their release.

## Translations

Every document has a French translation beside it: `README.fr.md`, and `docs/<name>_fr-FR.md`. English is the original. The first line of a
translation has the SHA-256 of the English text it translates, and CI fails when a document has no translation or changed since:

```sh
python3 helpers/check-translations.py --language fr-FR
python3 helpers/check-translations.py --language fr-FR --stamp docs/development_fr-FR.md
```

Change the translation together with the English document, and then write the new hash with `--stamp`.
