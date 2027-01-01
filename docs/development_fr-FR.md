<!-- translation-of: development.md sha256:916c49fe21451173780e3a763a2c9f9035fe3d55077757b3cf4c544ad1f8f25e -->
<!-- SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com> -->
<!-- SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: CC-BY-4.0 AND 0BSD -->

# Développement

[English](development.md)

Tazel a besoin du SDK .NET 10 ; `global.json` impose un SDK 10.0 et lance les tests avec Microsoft.Testing.Platform.

```text
dotnet build Tazel.slnx
dotnet test --solution Tazel.slnx
dotnet test --solution Tazel.slnx --coverlet --coverlet-output-format cobertura
dotnet run --project src/Canonique.Tazel -- build //... (in a module)
```

Chaque avertissement du compilateur et des analyseurs .NET est une erreur. Les paquets et leurs versions sont dans `Directory.Packages.props` ; les
outils (SharpFuzz, DocFX) sont dans `dotnet-tools.json`, restaurés par `dotnet tool restore`.

Sous Linux et macOS, `dotnet publish src/Canonique.Tazel -r <rid>` compile aussi le client en C (`src/Canonique.Tazel.Client`) avec `cc`, le met à la
place de `tazel` et nomme le programme .NET `tazel-net`. `-p:TazelClientCompiler="clang --target=aarch64-linux-musl -fuse-ld=lld -static"` prend un autre
compilateur, dont une autre plateforme a besoin, et `-p:TazelClient=false` omet le client. `dotnet build` et `dotnet run` s'en passent. Pour Windows, c'est MSVC qui le compile, et `helpers/publish-windows.ps1 -Rid win-x64 -Output <répertoire>` prépare son environnement et publie ; le programme .NET s'y appelle `tazel-net.exe`. Le client suit
les [Canonique CoreC Coding Standards](https://github.com/Canonique/coding-standards) ; son `.clang-format` demande clang-format 23.

Un `Makefile` GNU à la racine sert également d'assistant interne sous Linux et macOS (`make help`) pour compiler le client C11 de façon
incrémentale (`make client`, `make client-check`, `make client-format`) et piloter les tâches MSBuild/.NET (`make build`, `make test`,
`make coverage`, `make publish`, `make pack`, `make docs`, `make check-translations`). `BSDmakefile` invite les utilisateurs de BSD `make`
à lancer GNU Make (`gmake`).

## Tests

Les tests qui construisent avec un compilateur ou zig s'exécutent quand il y en a un dans le PATH, et sont sautés sinon. Ceux du client le compilent
avec `cc`, dont Linux et macOS ont besoin pour eux.

Les instantanés sont gardés avec [Snapshooter](https://github.com/SwissLife-OSS/Snapshooter) dans `tests/Canonique.Tazel.Tests/__snapshots__/`, par
`Snapshots.Match`. Un instantané qui diffère échoue avec les lignes qui diffèrent, quelques lignes autour de chacune, et le chemin du nouvel instantané
dans `__snapshots__/__mismatch__/` ; quand le changement est juste, mettez-le à la place de l'instantané enregistré et faites-en un commit. Un test sans
instantané enregistré en écrit un, sauf avec `SNAPSHOOTER_STRICT_MODE=true`, comme en CI, où il échoue.

## Fuzzing

Les analyseurs de ce qu'écrivent les utilisateurs (`tazel_custom.txt`, `tazel_options.txt`, `tazel_envs.txt`, les étiquettes, les fichiers de
dépendances, les lignes de commande, la `License` d'un module) sont des cibles de fuzzing. Avec
[libfuzzer-dotnet](https://github.com/Metalnem/libfuzzer-dotnet) :

```text
dotnet tool restore
dotnet publish fuzz/Canonique.Tazel.Fuzz -c Release -o artifacts/fuzz
dotnet sharpfuzz artifacts/fuzz/tazel.dll
libfuzzer-dotnet --target_path=artifacts/fuzz/Canonique.Tazel.Fuzz --target_arg=custom fuzz/corpus/custom
```

Une cible peut refuser une entrée avec l'exception de son genre ; toute autre exception, un blocage ou un plantage est une découverte. `fuzz/corpus/`
contient les entrées de départ.

## Mesures

```text
dotnet run -c Release --project benchmarks/Canonique.Tazel.Benchmarks -- --filter '*'
```

## CI

| Workflow | Ce qu'il exécute |
| --- | --- |
| `ci.yml` | le build et les tests sous Ubuntu 26.04 (avec Zig) et Windows Server 2025, la couverture de Linux et de Windows vers Codecov (`codecov.yml` : 95 %), DocFX, et si les traductions de la documentation sont à jour |
| `macos.yml` | le build et les tests sous macOS chaque nuit quand `main` a reçu des commits, et si une archive pour macOS démarre |
| `release.yml` | les archives d'une version publiée pour Linux, Windows et macOS, toutes construites sous Linux, et les paquets NuGet |
| `fuzzing.yml` | chaque cible de fuzzing pendant une minute sur une pull request et trente minutes chaque nuit |
| `codeql.yml` | CodeQL pour C# et les workflows |
| `dependency-review.yml` | les dépendances qu'ajoute une pull request |
| `zizmor.yml` | la sécurité des workflows |

Ce que plusieurs d'entre eux font se trouve dans `.github/actions` : `dotnet` met en place le SDK .NET, `zig` installe Zig, et `test-tools` installe ce
dont les tests ont besoin sur chaque système. Un workflow en prend un avec `uses: $/.github/actions/<name>`, à son propre commit.

Renovate propose une fois par semaine les mises à jour des paquets NuGet, des outils et des actions, une semaine après leur publication.

## Traductions

Chaque document a une traduction française à côté de lui : `README.fr.md`, et `docs/<name>_fr-FR.md`. L'anglais est le document d'origine. La première
ligne d'une traduction contient le SHA-256 du texte anglais qu'elle traduit, et la CI échoue quand un document n'a pas de traduction ou a changé depuis :

```sh
python3 helpers/check-translations.py --language fr-FR
python3 helpers/check-translations.py --language fr-FR --stamp docs/development_fr-FR.md
```

Modifiez la traduction avec le document anglais, puis écrivez le nouveau hash avec `--stamp`.
