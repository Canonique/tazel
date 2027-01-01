<!-- translation-of: messages.md sha256:c43492be1499c28e949ec433e3ec4da3a1e0415443701b8daec5795a28f7fbe6 -->
<!-- SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: CC-BY-4.0 AND 0BSD -->

# Messages pour les programmes

[English](messages.md)

Un programme qui lance Tazel, comme un IDE ou un système de CI, lit ses messages avec `--message-format=jsonl` ou `--message-format=xml`. Les
formats destinés aux humains sont dans [Commandes](commands_fr-FR.md#formats-des-messages).

```sh
tazel build //... --message-format=jsonl
```

```json
{"kind":"start","protocol":1,"tazel":"0.9.0"}
{"kind":"status","text":"loading the module for linux-amd64, debug"}
{"kind":"action","done":1,"total":2,"description":"Compiling a.c"}
{"kind":"success","message":"built 1 target"}
```

- **`jsonl` :** un objet JSON par ligne, son `kind` (le genre) d'abord.
- **`xml` :** un document `<tazel>` avec un élément par message, qui en contient un par champ. Les éléments d'une liste sont des `<item>`, les
  lignes d'un tableau des `<row>` avec des `<cell>`. Un caractère de contrôle que XML ne peut pas contenir devient U+FFFD. À la place d'un
  message `start`, `<tazel>` a les attributs `protocol` et `version`.

## Ce qui peut changer

- **De nouveaux genres et champs peuvent arriver avec chaque version de Tazel.** Ignorez ce que vous ne connaissez pas.
- **`protocol` augmente** quand un genre ou un champ disparaît ou change de sens. Arrêtez-vous, ou avertissez, quand il est plus grand que celui
  que vous connaissez.
- **Les textes sont pour les humains** et changent à tout moment, comme l'ordre des messages qui viennent d'actions différentes. Décidez
  d'après `kind`, `code` et `status`, et d'après le code de sortie de Tazel.
- Un champ sans valeur est omis.

## Les commandes qui affichent du JSON

`tazel version -o json` et les formats JSON de `tazel query` affichent un document. Avec `--message-format=jsonl`, il est le `text` d'un message
`output`, qui a alors `"format":"json"`. Pour avoir le document seul, n'utilisez pas `--message-format`.

## Les problèmes avec leur emplacement

Avec `jsonl` et `xml`, chaque problème qu'affiche un compilateur, un assembleur ou un éditeur de liens est aussi un message
`diagnostic`, après le message `action` ou `action-failed` dont `output` contient le texte entier. Tazel connaît les formes de
GCC, Clang, Zig, MSVC, GNU as, GNU ld, LLD et mold ; ce qu'il ne connaît pas se trouve seulement dans `output`. Un éditeur de
liens ne donne souvent pas de ligne, et parfois pas de fichier. Une action à jour ne s'exécute pas : ses avertissements ne
reviennent donc pas.

Une erreur des fichiers du projet qui nomme des emplacements donne un `diagnostic` pour chacun, puis un seul `error` avec le
texte entier.

## Genres et champs

| Genre | Champ | Valeur |
| --- | --- | --- |
| `start` | `protocol` | la version des messages, `1` |
| `start` | `tazel` | la version de Tazel |
| `status` | `text` | ce que Tazel fait en ce moment |
| `action` | `done` | le nombre d'actions terminées |
| `action` | `total` | leur nombre total |
| `action` | `description` | ce que fait l'action, comme `Compiling a.c` |
| `action` | `target` | le label de la cible à laquelle elle appartient |
| `action` | `output` | ce que sa commande a affiché |
| `action-failed` | `description` | comme ci-dessus |
| `action-failed` | `target` | comme ci-dessus |
| `action-failed` | `command` | la ligne de commande, une liste |
| `action-failed` | `output` | ce qu'elle a affiché |
| `error` | `code` | le code que prend `tazel explain` |
| `error` | `message` | ce qui ne va pas |
| `error` | `help` | que faire |
| `error` | `joke` | une phrase légère, pour les humains |
| `diagnostic` | `severity` | `error`, `warning` ou `note` |
| `diagnostic` | `code` | le code de l'erreur de Tazel, ou celui de l'outil, comme `CS1002`, `C2065` ou `-Wunused-variable` |
| `diagnostic` | `message` | ce qui ne va pas |
| `diagnostic` | `file` | le fichier, relatif au module, ou son chemin complet en dehors de celui-ci |
| `diagnostic` | `line` | la ligne, à partir de 1 |
| `diagnostic` | `column` | la colonne, à partir de 1, telle que l'outil la compte |
| `diagnostic` | `target` | le label de la cible en cours de construction, pour un problème d'un compilateur ou d'un éditeur de liens |
| `diagnostic` | `width` | le nombre de caractères concernés |
| `diagnostic` | `label` | ce qu'il faut dire à cet endroit |
| `diagnostic` | `source` | le texte de la ligne |
| `diagnostic` | `help` | que faire |
| `diagnostic` | `joke` | une phrase légère, pour les humains |
| `warning` | `message` | ce qu'il faut regarder |
| `success` | `message` | ce qui a réussi |
| `test-plan` | `total` | combien de tests seront lancés ou retrouvés ; avec plusieurs plateformes, un message pour chacune, à additionner |
| `test-started` | `label` | l'étiquette d'un test qui démarre ; un test retrouvé en cache ne démarre pas |
| `test` | `label` | l'étiquette du test |
| `test` | `status` | `passed`, `cached`, `failed`, `timed-out`, `flaky`, `flaky-failed`, `not-built`, `built-not-tested` ou `not-run` |
| `test` | `seconds` | sa durée |
| `test` | `reports` | les fichiers XML JUnit avec les cas du test, une liste, si son framework en écrit |
| `test-output` | `label` | l'étiquette du test |
| `test-output` | `text` | une ligne qu'il a affichée, avec `--test-output=streamed` |
| `test-log` | `label` | l'étiquette du test |
| `test-log` | `log` | tout ce qu'il a affiché |
| `test-summary` | `passed` | le nombre de tests réussis |
| `test-summary` | `failed` | le nombre d'échecs |
| `test-summary` | `not-tested` | le nombre de tests construits pour une autre plateforme ; omis à 0 |
| `test-summary` | `not-run` | le nombre de tests non lancés ; omis à 0 |
| `test-summary` | `total` | leur nombre total |
| `program` | `label` | l'étiquette du programme, avec `tazel run --print-command` |
| `program` | `program` | son fichier |
| `program` | `arguments` | ses arguments, une liste |
| `program` | `environment` | les variables qu'il reçoit en plus de celles de Tazel, une liste de `NOM=valeur` |
| `program` | `directory` | le répertoire où il démarre |
| `output` | `text` | ce que la commande affiche comme résultat |
| `output` | `format` | `json` quand le texte est un document JSON |
| `table` | `columns` | l'en-tête, une liste |
| `table` | `rows` | les lignes, chacune une liste |
| `explanation` | `code` | le code de l'erreur |
| `explanation` | `title` | son nom |
| `explanation` | `where` | les fichiers concernés |
| `explanation` | `text` | ce qu'elle signifie |
| `explanation` | `wrong` | un exemple qui la provoque |
| `explanation` | `right` | le même sans elle |
| `explanation` | `related` | des codes proches, une liste |
