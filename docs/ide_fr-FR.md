<!-- translation-of: ide.md sha256:7ce5184e3357da0d412c291cf6627a7a29f8d15c8d29a5735db7a65af81d7cc8 -->
<!-- SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: CC-BY-4.0 AND 0BSD -->

# Tazel pour les IDE

[English](ide.md)

Un IDE ou un serveur de langage demande trois documents à Tazel. Aucune de ces commandes ne construit quoi que ce soit.

| Commande | Ce qu'elle donne |
| --- | --- |
| `tazel ide workspace [labels] [-o <file>]` | les cibles avec leurs fichiers, leurs commandes et leurs emplacements, dans un seul document JSON |
| `tazel ide compdb [labels] [-o <file>]` | `compile_commands.json`, pour clangd et les autres outils qui connaissent ce format |
| `tazel ide script-options <file> [-o <file>]` | ce avec quoi un `MODULE.csx` ou un `BUILD.csx` est compilé |

Les labels choisissent des cibles ; sans eux, c'est `//...`, pour lequel `workspace` prend aussi les cibles avec le tag `manual` et
celles d'autres plateformes. `workspace` et `script-options` affichent leur document, ou l'écrivent
dans le fichier de `-o`, dont le répertoire est créé s'il n'existe pas. Les options d'un build, comme `--mode` et `--platform`,
valent pour `workspace` et `compdb`.

Ce qui se passe pendant un build, comme les erreurs avec leur emplacement et les tests en cours, arrive sous forme de
[messages](messages_fr-FR.md).

## Le modèle d'un module

```sh
tazel ide workspace
```

```json
{
  "version": "0.1",
  "tazel": "0.9.0",
  "root": "/home/me/hello",
  "module": { "group": "com.example", "name": "hello", "version": "1.0.0" },
  "configuration": { "mode": "debug", "platform": "linux-amd64", "outputs": ".tazel/out/…" },
  "targets": [
    {
      "label": "//app:hello", "kind": "CC.Executable", "file": "app/BUILD.csx", "line": 2, "column": 15,
      "tags": [], "depends": ["//lib:greet"], "runnable": true, "test": false,
      "sources": ["app/main.c"], "headers": [], "includeDirectories": [".", "lib/include"], "defines": [],
      "compile": [{ "file": "app/main.c", "arguments": ["/usr/bin/clang", "…"] }],
      "toolchain": { "name": "clang on PATH", "c": "/usr/bin/clang", "cpp": "/usr/bin/clang++" },
      "outputs": [".tazel/…/hello"], "executable": ".tazel/…/hello"
    }
  ],
  "watch": ["/home/me/hello/MODULE.csx", "…"]
}
```

- **Les chemins** sont relatifs à `root`, sauf ceux de `watch`, qui sont complets. Les commandes s'exécutent dans `root`.
- **`line` et `column`** sont l'emplacement du nom de la cible, à partir de 1. Quand le nom est assemblé par du code, la colonne est
  le début de la ligne.
- **`includeDirectories` et `defines`** sont ceux que reçoivent ses compilations, avec ce qui vient des cibles dont elle dépend.
  Toutes les options sont dans `compile`.
- **`executable`** est le fichier que lance un débogueur. Il existe après un build de la même configuration ;
  `tazel run --print-command` le construit et dit comment le lancer.
- **`incompatible`** dit pourquoi une cible ne se construit pas pour la plateforme, et **`error`** pourquoi elle ne peut pas être
  planifiée, par exemple à cause d'une source qui n'existe pas encore. Une telle cible n'a ni fichiers ni commandes, et les
  autres n'en souffrent pas.
- **`watch`** contient les fichiers de projet et les réglages qui ont été lus, et les endroits où des réglages seraient lus. Quand
  l'un d'eux change, apparaît ou disparaît, redemandez le document. Redemandez-le aussi quand un répertoire reçoit un nouveau
  `BUILD.csx`, ou quand un fichier apparaît ou disparaît dans un paquet qui utilise `Glob`.

Quand un fichier de projet contient lui-même une erreur, il n'y a pas de document : la commande se termine avec 1, et avec
`--message-format=jsonl` chaque erreur est un message `diagnostic` avec son emplacement.

## Les fichiers de projet dans un serveur de langage

```sh
tazel ide script-options app/BUILD.csx
```

Le document contient le type `globals`, dont un fichier de projet voit les membres, les `imports`, les espaces de noms qu'il voit
sans `using`, et les `references`, les chemins complets des assemblies. Un `BUILD.csx` a aussi ceux des plugins de son module,
pour lesquels Tazel démarre les plugins. `language` vaut `csharp-script/latest`.

## Les versions

`version` appartient aux documents de `workspace` et de `script-options`, et non à Tazel. Avec `0.x`, un champ peut encore changer ou
disparaître, et le deuxième nombre augmente alors. À partir de `1.0`, de nouveaux champs ne touchent pas au premier nombre, qui
augmente quand un champ disparaît ou change de sens. Ignorez les champs que vous ne connaissez pas. `compile_commands.json` a le
format de Clang.
