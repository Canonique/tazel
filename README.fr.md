<!-- translation-of: README.md sha256:dc1076031de81404c3b2d3235daf90b4153313990df20d54d9b19ab18f19545e -->
<!-- SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com> -->
<!-- SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: MIT -->

# Tazel

[English](README.md)

Tazel est un système de build et un gestionnaire de paquets pour C, C++, Objective-C, Objective-C++ et Zig, écrit en C#
pour .NET 10. Un module a un `MODULE.csx` à sa racine et un `BUILD.csx` dans chaque paquet ; les deux sont des scripts C#.
Les cibles sont nommées par des étiquettes, comme dans Bazel : `//app:greeter`, `//:math`, `@dep//:lib`.

```cs
// BUILD.csx
using Canonique.Tazel.Dsl.Build.Prelude;

var math = CC.StaticLibrary("math", new()
{
    Sources = new Glob("src/math/*.cpp"),
    Headers = new Glob("include/math/*.hpp"),
    IncludeDirectories = ["include"],
    CppCompilerOptions = ["-std=c++23"],
    Visibility = Visibility.Public
});

CC.Executable("greeter", new()
{
    Sources = ["src/main.cpp"],
    Depends = ["//:math"],
    RuntimeData = ["assets/messages.txt"]
});

CC.Test("math_test", new() { Sources = ["tests/math_test.cpp"], Depends = ["//:math"] });
```

```text
tazel build //...
tazel run //:greeter -- --language en
tazel test //... --feature asan
tazel build //... --platform linux-aarch64 --mode release
tazel package
```

- **Familles :** `CC` (C et C++ ; le langage de chaque fichier vient de son extension), `ObjectiveC` (avec des fichiers C
  et C++ à côté) et `Zig` (modules, bibliothèques, exécutables et tests à partir d'un fichier racine).
- **Les chaînes d'outils** se déclarent comme dans Bazel, avec des fonctionnalités qui portent des options par action, et
  s'enregistrent dans `MODULE.csx` ; sans elles, Tazel utilise le clang, le gcc ou le zig de la machine.
- **Les builds** exécutent chaque commande du compilateur directement, plusieurs à la fois. Une action n'est relancée que si
  le contenu de sa commande, d'une entrée ou d'une sortie a changé.
- **Les dépendances** vers d'autres modules viennent de leurs archives `.tazel.tar.xz` reproductibles, vérifiées par leur
  SHA-256.

La [documentation](docs/README_fr-FR.md) décrit les fichiers de projet, les commandes et la construction de Tazel.

## Installer Tazel

Tazel fonctionne avec le runtime .NET 10. Chaque [version](https://github.com/Canonique/tazel/releases) a une archive pour
Linux (`linux-x64`, `linux-arm64`, et `linux-musl-x64`, `linux-musl-arm64` pour les systèmes musl comme Alpine), macOS
(`osx-arm64`, `osx-x64`) et Windows (`win-x64`, `win-arm64`), et un fichier `.sha256sums` pour les vérifier :

```text
sha256sum --check --ignore-missing tazel-0.8.6.sha256sums
tar -xJf tazel-0.8.6-linux-x64.tar.xz
tazel-0.8.6-linux-x64/tazel version
```

Ajoutez le répertoire extrait au `PATH`. Sous Windows, extrayez le `.zip` et lancez `tazel.exe`.

Un module qui a des `dependencies` a aussi besoin de la bibliothèque Z3, qui choisit leurs versions. Les archives pour
`win-x64` et `osx-x64` la contiennent. Ailleurs, installez-la : `libz3-4` sous Debian et Ubuntu, `z3-libs` sous Fedora, `z3`
sous Arch Linux, Alpine, FreeBSD et Homebrew ; sur `win-arm64`, placez à côté de `tazel.exe` la `libz3.dll` d'une
[version de Z3](https://github.com/Z3Prover/z3/releases) pour arm64.

Les plugins se construisent avec les paquets NuGet `Canonique.Tazel.PluginSdk` et `Canonique.Tazel.PluginApi`
([plugins](docs/plugins_fr-FR.md)).

## Construire Tazel

```text
dotnet build Tazel.slnx
dotnet test --solution Tazel.slnx
dotnet run --project src/Canonique.Tazel -- version
```

## Licence

Tazel est sous [licence MIT](LICENSE.txt), avec les [concessions de brevets](PATENTS.md) de Progmasoft et de Canonique. Le
texte de la documentation dans `docs/` est sous [CC BY 4.0](LICENSES/CC-BY-4.0.txt), et ses exemples de code
ainsi que les schémas JSON de `schemas/` sous [0BSD](LICENSES/0BSD.txt). Les bibliothèques livrées avec Tazel sont listées dans
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
