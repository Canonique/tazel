<!-- translation-of: architecture.md sha256:33d58366f031e1849f149d5c5834b7f9eaa9dbbc05d58b2a48699c50b1a005e7 -->
<!-- SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com> -->
<!-- SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: CC-BY-4.0 AND 0BSD -->

# Architecture

[English](architecture.md)

## Projets

| Projet | Ce que c'est |
| --- | --- |
| `src/Canonique.Tazel.Dsl` | les types avec lesquels s'écrivent les fichiers de projet ; les scripts ne référencent que cette assembly |
| `src/Canonique.Tazel` | la commande `tazel` |
| `src/Canonique.Tazel.Client` | ce qu'un utilisateur lance comme `tazel`, en C11 : il remet `build`, `test` et `query` à un daemon qui tourne, et lance `tazel-net`, le programme de `src/Canonique.Tazel`, pour tout le reste |
| `src/Canonique.Tazel.PluginApi` | l'API des plugins et de leurs étapes de build (NuGet `Canonique.Tazel.PluginApi`) |
| `src/Canonique.Tazel.PluginSdk` | le SDK de projet MSBuild des plugins et la tâche qui les empaquette |
| `src/Canonique.Tazel.PluginTemplates` | `dotnet new tazel-plugin` |
| `src/Canonique.Tazel.FermeDeCompilation` | la Ferme de Compilation, le serveur de Tazel pour le cache et l'exécution à distance : le programme `tazel-ferme`, que lance `tazel ferme`, pour que lui seul ait besoin d'ASP.NET Core |
| `src/Canonique.Tazel.Reapi` | les messages, les clients et les bases de services de la Remote Execution API, pour le client de Tazel et la Ferme, et ceux du protocole entre une Ferme et ses workers |
| `src/Canonique.Tazel.Guest` | `tazel-guest`, le premier processus de l'invité Linux de la MicroVM |
| `microvm/` | les options du noyau de l'invité et `build.cs`, qui construit l'image de l'invité |
| `src/Shared` | l'écriture d'archives reproductibles, compilée dans tazel et dans la tâche du SDK |
| `tests/Canonique.Tazel.Tests` | les tests xUnit, avec CsCheck pour les propriétés et Snapshooter pour les instantanés |
| `benchmarks/Canonique.Tazel.Benchmarks` | les mesures BenchmarkDotNet des analyseurs |
| `fuzz/Canonique.Tazel.Fuzz` | les cibles SharpFuzz pour libFuzzer |

## Espaces de noms de tazel

| Espace de noms | Ce qu'il fait |
| --- | --- |
| `Canonique.Tazel.Cli` | lit la ligne de commande en commandes typées, sélectionne les cibles, exécute les commandes |
| `Canonique.Tazel.Label` | lit les étiquettes et les motifs de paquets |
| `Canonique.Tazel.Project` | trouve le module et ses paquets, exécute les fichiers de projet, vérifie les cibles et ce dont elles dépendent |
| `Canonique.Tazel.Driver` | choisit les chaînes d'outils, planifie les actions, les exécute avec le cache d'actions, lance les tests |
| `Canonique.Tazel.Archive` | écrit et extrait les archives `.tazel.tar.xz` et lit les `.sha256sums` |
| `Canonique.Tazel.Output` | affiche par Spectre.Console |
| `Canonique.Tazel.Dsl.Custom`, `.Lexer`, `.Parser` | `tazel_custom.txt` |
| `Canonique.Tazel.Dsl.Options` | `tazel_options.txt`, avec l'analyseur lexical de `tazel_custom.txt` |
| `Canonique.Tazel.Dsl.Envs` | `tazel_envs.txt` et les valeurs que lit `GetEnvironment.From`, avec le même analyseur lexical |

## Un build

1. `CommandLine` lit les arguments en une `BuildCommand`, une `TestCommand` ou une `RunCommand` ; rien, ensuite, ne regarde de nouveau
   le texte.
2. `Workspace` trouve le `MODULE.csx` le plus proche, l'exécute, extrait et charge les archives dont il dépend, et exécute tous les
   `BUILD.csx` de chaque module en une fois. Un fichier de projet déclare ses cibles et ses chaînes d'outils par les méthodes statiques
   des préludes, qui les enregistrent pour le fichier en cours d'exécution.
3. `Workspace` vérifie chaque cible : ses réglages, ce dont elle dépend, la visibilité, et qu'aucune cible ne dépende d'elle-même par
   d'autres.
4. `Selector` transforme les étiquettes en cibles, en laissant hors des motifs ce qui est `manual` ou ne se construit pas pour la
   plateforme.
5. `ToolchainChooser` choisit la chaîne d'outils de chaque famille ; `Planner` transforme chaque cible en actions : une compilation par
   fichier, puis l'archive ou l'édition de liens, ou une commande zig.
6. `Executor` exécute les actions dès que ce qu'elles lisent est produit, au plus `--jobs` à la fois, en sautant celles que l'`ActionCache`
   trouve à jour. Les enregistrements auxquels il compare sont des lignes de `.tazel/state.sqlite3`, l'`ActionStore` du module : une par
   action, avec son ActionId pour clé (le SHA-256 de l'étiquette de sa cible, de son genre et du chemin de sa première sortie), et
   l'empreinte de chaque entrée, de chaque en-tête découvert et de chaque sortie. Avant qu'il commence, `OutputChecks` refuse un graphe où
   deux actions écrivent un même fichier, où deux sorties ne diffèrent que par la casse, ou où une sortie se trouve dans une autre.
   `OutputLayout` place les sorties sous `.tazel/out/<platform>-<mode>/<configuration fingerprint>/`, et après un build réussi
   `ConfigurationAlias` y fait pointer le lien `current` de cette plateforme et de ce mode. Les parcours sous `.tazel/` passent par
   `FileTree`, qui ne suit jamais un lien, et ne voient donc pas les sorties deux fois par `current`. Une compilation porte une `Identity`,
   le chemin logique de son objet ; son ActionId nomme son répertoire privé `.tazel/build/<platform>-<mode>/actions/<id>/` (`out/`, `deps/`,
   `logs/`), où l'exécuteur garde aussi la sortie de sa dernière exécution. Avant le cache d'actions, l'exécuteur interroge `ActionGraph`,
   les actions sous forme d'un graphe Cadre Celeste gardé dans `.tazel/graph/` : un nœud par action dépend de sa clé (une entrée), des
   actions qu'elle lit et des fichiers qu'elle a lus et écrits (des entrées vérifiées par leur marque, puis par leur contenu). Une action
   verte est sautée sans lire un fichier ; une action produite, ou que le cache d'actions a trouvée à jour, est enregistrée, avec les
   empreintes de ses sorties pour valeur.
7. `TestRunner` lance les tests construits, dans leurs répertoires de runfiles, et l'affichage donne le résumé. Leurs journaux et leurs
   réussites enregistrées se trouvent dans `testlogs/` du répertoire de la configuration, avec pour clé le `OutputLayout.TestKey` de
   l'étiquette canonique.

## Le client et le daemon

`tazel` est un petit programme en C11 (`src/Canonique.Tazel.Client`). Il connaît trois commandes par leur nom :
`build`, `test` et `query`. Pour elles, il se connecte au socket Unix du daemon et envoie les mots tels qu'ils ont été tapés, le répertoire
de travail, l'environnement et la taille du terminal. Il affiche ensuite ce qui revient et se termine avec le code de sortie de la commande.
Il ne lit pas les mots plus avant : le seul analyseur est `CommandLine`, en C#.

Pour toute autre commande, et quand aucun daemon ne tourne ou que le daemon ne prend pas la commande, le client lance `tazel-net` à sa propre
place. C'est Tazel lui-même, le programme .NET, dans le même répertoire. Windows ne sait pas mettre un programme à la place d'un autre ;
le client y lance donc `tazel-net.exe`, l'attend et se termine avec son code de sortie.

Ce qui diffère entre les systèmes est derrière `Tazel.Platform.h`, avec `Tazel.Platform.Posix.c` pour Linux et macOS et
`Tazel.Platform.Windows.c`. Tout ce qui passe par là est en UTF-8 ; sous Windows, ce fichier le convertit en UTF-16 et inversement.

Le client en C ne démarre jamais le daemon. `tazel-net` le fait, dans `DaemonStart`, après n'en avoir trouvé aucun : le droit d'une commande
d'en démarrer un dépend des options de l'utilisateur, et seul C# les lit. Un fichier qu'un seul processus tient ouvert empêche deux commandes
d'en démarrer chacune un.

`DaemonRunRequest` décrit la demande et `DaemonFrames` la réponse. Un client et un daemon de builds différents ne travaillent pas ensemble :
les deux comparent la taille, la date et l'en-tête de `tazel.dll`, et le daemon décline quand ils diffèrent.

Entre les commandes, le daemon garde deux choses pour chacun des derniers modules utilisés (`WarmGraphs`) : le graphe des actions et les plans
des cibles (`PlanGraph`). Le module lui-même est chargé à chaque commande. `PlanInputs` écrit tout ce dont un plan est fait, et un plan reste
tant que ce texte est le même. Ce qu'un planificateur commence à lire doit donc entrer aussi dans `PlanInputs`. Un plan qui contient du code du
module ou d'un plugin garderait tout ce module en mémoire ; il est donc abandonné, comme l'est celui que les huit dernières commandes n'ont pas
demandé.

### Pourquoi le client est écrit en C

**Pourquoi pas C# :** un client est un nouveau processus pour chaque commande, et .NET met plus de temps à démarrer qu'un build qui n'a rien à
faire n'en prend dans le daemon. Avec 1 000 sources sur un ordinateur portable, un tel build prenait 335 ms avec le client en C# et 237 ms avec
celui-ci. Le travail lui-même reste en C#, dans un processus déjà démarré.

**Pourquoi pas C++ :** le client ouvre un socket, envoie quelques chaînes, copie des octets et lance un autre programme. Rien de cela n'a besoin de
ce que C++ ajoute. Il a un seul tampon qui grandit, pas de types dont les règles seraient à protéger, pas de templates et pas d'exceptions. Sans
C++, il n'a pas non plus besoin du runtime C++, et le programme pour Linux fait 40 Ko sans bibliothèque partagée.

Cela vaut tant que le client reste petit. Ce qui demande plus que ce qu'offre C a sa place dans le daemon.

## L'archive d'un module

`$group.$module-$version.tazel.tar.xz` contient les fichiers du module sous un seul répertoire de ce nom : triés, sans propriétaire, datés de
l'epoch, en `0644` ou `0755`, compressés par Lzma.Net avec un seul thread. Deux archives des mêmes fichiers ont les mêmes octets. L'extraction
refuse les liens, les périphériques, les chemins absolus, `..`, plus d'un répertoire racine, plus de 100 000 entrées et plus de 1 Gio.
