<!-- translation-of: commands.md sha256:9344687a0d8fce4b9cf2d5ad9d1969e9ddaaf1a826ce8f3fa2372e4aa5c67df8 -->
<!-- SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com> -->
<!-- SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: CC-BY-4.0 AND 0BSD -->

# Commandes

[English](commands.md)

| Commande | Ce qu'elle fait |
| --- | --- |
| `tazel build [labels]` | construit les cibles des étiquettes ; sans étiquette, celles du paquet du répertoire courant |
| `tazel test [labels]` | construit les tests des étiquettes et les lance ; statut de sortie 3 quand tout est construit et qu'un test échoue, 1 quand quelque chose n'est pas construit |
| `tazel run <label> [-- arguments]` | construit un exécutable ou un test et le lance |
| `tazel coverage [labels]` | lance les tests avec la couverture LLVM et écrit `coverage/coverage.lcov` dans la configuration de couverture |
| `tazel query <expression>` | répond sur les cibles et sur ce dont elles dépendent |
| `tazel cquery <expression>` | la même chose, pour la plateforme et le mode de la commande |
| `tazel aquery <expression>` | affiche les actions des cibles |
| `tazel new <name> [--force]` | crée de façon interactive un nouveau module dans `<name>/` (`MODULE.csx`, `.gitignore`, `git init`) |
| `tazel init [--force]` | initialise de façon interactive un module dans le répertoire courant |
| `tazel git add` | ajoute à l'index les fichiers du module avec le `git` du système, en respectant `.gitignore` |
| `tazel log cache\|workspace\|what-ran\|what-failed\|what-up\|snoop\|daemon\|registries` | consultation, sans rien changer, du cache, de la racine du module, des exécutions récentes, de l'état du daemon et des registres effectifs |
| `tazel log why <label>` | pourquoi les actions de la cible ont été exécutées au dernier build : pour chacune, la première cause (une entrée modifiée, supprimée ou nouvellement lue avec l'ancien et le nouveau début de son SHA-256, une commande modifiée, une sortie modifiée à l'insu du build, aucun enregistrement antérieur, ou `--nocache`/`--recompile`) et la chaîne des reconstructions entre cette cause et l'action ; la commande lit `.tazel/logs/why.json`, que chaque build réécrit, et ne charge aucun `BUILD.csx` |
| `tazel trace [--output <file>]` | le chemin critique du dernier build : la chaîne d'actions, chacune attendant la précédente, qui a décidé de sa durée, avec le temps de chaque action et la part du chemin dans cette durée ; `--output` écrit la chronologie (Chrome Trace Event JSON, une ligne par file d'actions parallèles) pour Perfetto ou `chrome://tracing` ; chaque build la garde dans `.tazel/logs/trace.json` |
| `tazel doctor` | vérifie les compilateurs locaux, le runtime, git, KVM/MicroVM sous Linux et l'état du daemon, sans avoir besoin d'un module |
| `tazel dump [--cadre-celeste=...] [-o text\|json]` | examine l'état du daemon .NET qui tourne et de Cadre Celeste, sans démarrer de daemon |
| `tazel ide workspace [labels] [-o <file>]` | le modèle du module pour un IDE, dans un seul document JSON ([Tazel pour les IDE](ide_fr-FR.md)) |
| `tazel ide compdb [labels] [-o <file>]` | écrit un `compile_commands.json` déterministe pour les cibles C/C++/ObjC (par défaut `//...`) |
| `tazel ide script-options <file> [-o <file>]` | ce avec quoi un `MODULE.csx` ou un `BUILD.csx` est compilé, pour un serveur de langage |
| `tazel fetch [<target-pattern>...]` | télécharge et vérifie les modules et les plugins dont le module dépend, sans rien construire ; avec des motifs, seulement les modules des registres dont ces cibles ont besoin |
| `tazel vendor` | copie dans `vendor/` les modules des registres et leurs manifestes |
| `tazel clean [--expunge] [--dry-run]` | supprime les sorties, les journaux des tests, le cache de zig et les fichiers de projet compilés ; `--expunge` déplace tout `.tazel` dans la corbeille (voir `tazel trash`) ; `--dry-run` liste ce qui serait supprimé ou déplacé, et ne change rien |
| `tazel doc [<subject> [<subtopic>...]] [--short\|--long]` | la documentation en pur Markdown sur la sortie standard, hors ligne : l'index, `cli [<command>...]` (l'aide des commandes) ou un sujet de cette documentation ; un sujet inconnu est `error[E0100]` avec une suggestion |
| `tazel machine-readable cli [--format proto\|json] [--output <file>]` | toutes les commandes, options et valeurs de la ligne de commande, tirées du modèle qu'utilisent l'analyseur et `tazel help`, sous la forme du message `tazel.cli.v1.Cli` de [`cli.proto`](../src/Canonique.Tazel/Cli/Protos/tazel/cli/v1/cli.proto) (schéma 1) : protobuf par défaut, ou sa forme JSON. Le protobuf binaire va dans `--output` ou vers une sortie standard redirigée, et il est refusé sur un terminal |
| `tazel plugin trust [--allow-programs] <archive>\|untrust <group.name\|sha256>\|trusted` | les plugins que vous autorisez à s'exécuter, par le SHA-256 de leur archive ([Plugins](plugins_fr-FR.md#confiance)) |
| `tazel toolchain list\|which\|doctor\|fetch [--platform <name>]` | `list` montre les chaînes d'outils que MODULE.csx enregistre, où chacune s'exécute et pour quoi elle construit ; `which` montre la chaîne d'outils que prendrait un build pour la plateforme, pour chaque famille de langages, et pourquoi ; `doctor` liste les compilateurs et les outils de cette machine avec leurs versions ; `fetch` télécharge les archives des chaînes d'outils enregistrées dans `$TAZEL_HOME/Toolchains/` pour des builds hors ligne |
| `tazel ferme serve\|token create <name>\|token list\|token revoke <name>` | le serveur de cache distant de Tazel et ses jetons ([Ferme de Compilation](ferme_fr-FR.md)) |
| `tazel trash list\|size\|restore <fingerprint>\|empty [--older-than <days>] [--dry-run]` | les caches que `clean --expunge` a déplacés dans `$TAZEL_HOME/Projects/<key>/Trash/` : les liste (du plus récent au plus ancien), additionne leur taille, en remet un dans le `.tazel/` de son module (refusé tant qu'il en existe un ; une empreinte se donne par au moins 8 chiffres), ou les supprime, tous ou ceux de plus de `--older-than` jours |
| `tazel cache keygen [--algorithm ed25519+ml-dsa-65\|ml-dsa\|ml-dsa-65\|ml-dsa-87\|ed25519\|ecdsa-p384\|ml-kem-768]` | affiche une paire de clés pour signer les résultats d'un cache distant ([Cache distant](remote-cache_fr-FR.md)) |
| `tazel cache validate [--remote]` | vérifie les enregistrements de `.tazel` et, avec `--remote`, le cache distant, l'exécuteur distant et leurs clés ; ne change rien |
| `tazel cache repair [--remote]` | supprime les enregistrements abîmés ; avec `--remote`, stocke de nouveau ce qui manque au cache distant |
| `tazel package [--list] [--allow-dirty] [--output-dir <dir>]` | écrit `.tazel/package/$group.$module-$version.tazel.tar.xz` et son `.sha256sums` (`--list` montre les fichiers et leurs tailles sans rien écrire) ; les fichiers compilés sont refusés, de même que ceux qui ne sont dans aucun commit de Git, sauf avec `--allow-dirty` |
| `tazel push [--registry <name>] [--allow-dirty] [--noverify] [--dry-run]` | met le module dans un registre qui est un répertoire, une fois que l'archive se construit et réussit ses tests à elle seule : [Publier un module](#publier-un-module) |
| `tazel yank [--registry <name>] (--reason <text> \| --undo) <group>:<name>@<version>` | retire une version d'un module, ou annule ce retrait : [Retirer une version](#retirer-une-version) |
| `tazel custom <name> [arguments]` | lance une commande du `tazel_custom.txt` du répertoire courant |
| `tazel prompt [--nopath]` | prend des commandes l'une après l'autre, sans le mot `tazel` : [L'invite](#linvite) |
| `tazel version [-V\|--verbose] [-o\|--output text\|json]`, `tazel help [command] [--short\|--long]` | affichent la version (au besoin détaillée ou en JSON), ou ce que fait Tazel ou une commande (longueur moyenne par défaut, `--short` bref, `--long` complet) |
| `tazel explain <code> [--short\|--long]` | explique un code d'erreur (`--short` en une ligne, moyen par défaut, `--long` complet avec des exemples et les codes voisins) |
| `tazel license [--output\|-o text\|md\|markdown\|rst]` | affiche sur la sortie standard la licence MIT de Tazel, le Progmasoft Patent Grant 1.1 et les licences des bibliothèques livrées |
| `tazel shell-completion bash\|zsh\|fish\|powershell` | affiche sur la sortie standard un script de complétion pour le shell (PowerShell 5.1 ou plus ; par exemple `source <(tazel shell-completion zsh)`) |

## Complétion du shell

`tazel shell-completion` écrit un script de complétion sur la sortie standard et fonctionne hors de tout module.

```sh
# Bash
source <(tazel shell-completion bash)

# Zsh
source <(tazel shell-completion zsh)

# Fish
tazel shell-completion fish > ~/.config/fish/completions/tazel.fish
```

```powershell
# PowerShell 5.1 or later
tazel shell-completion powershell | Out-String | Invoke-Expression
```

Des gestionnaires de plugins peuvent se servir directement dans ce dépôt :

- **Oh My Zsh :** clonez dans `$ZSH_CUSTOM/plugins/tazel` et ajoutez `tazel` à `plugins=(...)` dans `~/.zshrc` :
  ```sh
  git clone https://github.com/Canonique/tazel.git "${ZSH_CUSTOM:-$HOME/.oh-my-zsh/custom}/plugins/tazel"
  ```
- **Fisher (Fish) :**
  ```fish
  fisher install Canonique/tazel
  ```

## L'invite

`tazel prompt` prend les commandes de Tazel l'une après l'autre, sans le mot `tazel`, et garde le répertoire où elles s'exécutent :

```text
$ tazel prompt
Tazel, version 0.9.0
Copyright (c) 2026 Canonique

/home/user/example> build //app:hello && test
…

/home/user/example> :cd app
/home/user/example/app> query //... > targets.txt
```

| Écrit | Signifie |
| --- | --- |
| `a ; b` | `b` s'exécute après `a` |
| `a && b`, `a \|\| b` | `b` s'exécute quand la dernière commande exécutée a réussi, ou quand elle a échoué |
| `> file`, `>> file` | la sortie standard va dans un nouveau fichier, ou à la fin d'un fichier |
| `2> file`, `2>> file` | de même pour l'erreur standard |
| `&> file`, `&>> file` | de même pour les deux |
| `2>&1`, `1>&2` | l'une va là où va l'autre à cet endroit ; les redirections se lisent depuis la gauche |
| `"…"`, `'…'`, `` `…` `` | des espaces et des opérateurs dans un mot ; il n'y a pas d'échappement, un chemin de Windows n'en a donc pas besoin |
| `# …` | un commentaire, au début d'une ligne ou après une espace |
| `:cd <path>`, `:pwd`, `:help`, `:quit` | les commandes propres à l'invite ; `~` est votre répertoire personnel |

C'est pareil sur chaque plateforme. Un fichier qui ne peut pas être ouvert empêche sa commande de s'exécuter. Il n'y a ni `|`, ni `<`, ni `&` en
arrière-plan, ni variables, ni motifs : `exec '…'` donne une ligne au shell de la plateforme.

| Touche | Effet |
| --- | --- |
| Entrée | envoie l'entrée, aussi à côté de commandes en cours ; si elle est incomplète, erronée ou en conflit avec elles, le dit en dessous et laisse l'entrée en place |
| Maj+Entrée, Ctrl+J | commence une nouvelle ligne, qui sépare les commandes comme `;`, sauf après `&&` et `\|\|` et entre guillemets |
| Gauche, Droite, Début, Fin | se déplacent dans l'entrée |
| Haut, Bas | se déplacent entre ses lignes, et depuis la première et la dernière dans l'historique |
| Tab | complète les commandes, les options, leurs valeurs et les chemins, et affiche les choix |
| Alt+Entrée | envoie l'entrée pour le moment où tout ce qui a été envoyé avant sera terminé ; Haut dans une entrée vide reprend la dernière qui attend |
| Ctrl+C | arrête tout ce qui s'exécute et abandonne ce qui attend ; sinon, efface l'entrée |
| Ctrl+D, `:quit` | quittent l'invite |

Les terminaux qui ont le [protocole clavier de kitty](https://sw.kovidgoyal.net/kitty/keyboard-protocol/) distinguent Maj+Entrée d'Entrée ; Ctrl+J
fonctionne dans tous. Les lignes collées attendent Entrée dans l'entrée. `--nopath` affiche `>` au lieu du répertoire.

L'éditeur reste sous les messages pendant que des commandes s'exécutent, et dès que deux entrées s'exécutent, chaque ligne porte le numéro de la
sienne. Deux entrées sont en conflit quand elles écrivent toutes deux l'état d'un même module (`build`, `test`, `fetch`, `clean`), quand elles
écrivent le même fichier, quand l'une change ce qui appartient à l'installation (`trash empty`, `plugin`, `settings`) et que l'autre fait plus que
lire, ou quand l'une a besoin du terminal pour elle seule (`run`, `exec`, `custom`, `new`, `login`). Rien ne peut être envoyé pendant qu'une telle
commande a le terminal. Les commandes qui ne font que lire, comme `help` et `query`, ne sont en conflit avec rien.

L'historique est `$TAZEL_HOME/User/prompt_history`, avec au plus 1 000 entrées, que vous seul pouvez lire. Une entrée avec un en-tête d'un cache ou
d'un exécuteur distant, ou avec quelque chose qui s'appelle un jeton, une clé ou un mot de passe en anglais, n'y est pas écrite. Les autres secrets
ne se distinguent pas du texte.

Chaque commande s'exécute dans son propre processus. Quand l'entrée standard n'est pas un terminal, `tazel prompt` lit ligne par ligne jusqu'à
la première ligne qui échoue, et se termine avec son code de sortie ; les commandes ne reçoivent alors aucune entrée :

```sh
printf 'build\ntest > test.log\n' | tazel prompt
```

## Options

Les options longues prennent leur valeur après une espace, `=` ou `:` : `--platform linux-aarch64`, `--platform=linux-aarch64`,
`--platform:linux-aarch64`. Une liste se place après `=` ou `:`, séparée par des virgules sans espaces, et `\,` est une virgule
d'une valeur ; une valeur après une espace est une seule valeur. Une liste et une option répétée gardent leur ordre :
`--compiler-options=-O2,-g` équivaut à `--compiler-options -O2 --compiler-options -g`. Les options peuvent se placer n'importe où
avant `--`. Une commande, une option ou une valeur mal écrite reçoit une suggestion qui garde la façon dont elle était écrite :
`--color:awlyas` suggère `--color:always`.

| Option | Commandes | |
| --- | --- | --- |
| `--color always\|auto\|never` | toutes | les couleurs |
| `--progress always\|auto\|never` | toutes | le compteur `[done/total]` d'un build |
| `--quiet` | toutes | seulement les problèmes et la sortie de ce qui a été lancé |
| `--message-format rich-stdio\|script-friendly-stdio\|jsonl\|xml` | toutes | la forme des messages ; `rich-stdio` par défaut |
| `--message-language auto\|en-us\|fr-fr\|pt-br\|de-de\|ko-kr\|zu-za\|en-au\|ru-ru` | toutes | la langue de `rich-stdio` ; `auto`, par défaut, prend celle du système, ou `en-us`. Pour l'instant, elle ne traduit que les mots « error », « warning », « help » et « success », et les messages sont en anglais |
| `--dotnet-settings Name=Value[,...]` | toutes | le runtime .NET de ce processus Tazel ([plus bas](#le-runtime-net-de-tazel)) |
| `--nouser-options` | toutes | le `tazel_options.txt` de l'utilisateur, dans `$TAZEL_HOME/User/`, n'est pas lu |
| `--noproject-options` | toutes | les autres couches de `tazel_options.txt` ne sont pas lues : les répertoires au-dessus, celle de cette machine pour le projet dans `$TAZEL_HOME/Projects/<key>/`, et celle du répertoire courant |
| `--nooptions` | toutes | aucun `tazel_options.txt` n'est lu, comme avec `--ignore_all_rc_files` de Bazel ; chaque option garde sa valeur par défaut |
| `--help`, `-h` | toutes | l'aide de la commande |
| `--mode debug\|release` | build, run, test | `debug` par défaut |
| `--platform <name>` | build, run, test, toolchain which | la plateforme pour laquelle construire : un nom intégré, l'étiquette d'une plateforme que le module déclare (`//platforms:board`), ou un nom court que MODULE.csx lui donne |
| `--jobs <n>` | build, run, test | combien d'actions s'exécutent à la fois |
| `--io-priority normal\|low\|idle` | build, run, test, coverage | la priorité d'entrée-sortie de Tazel et des compilateurs, éditeurs de liens et tests qu'il lance, à la place du `--io_nice_level` de Bazel, réservé à Linux : sous Linux `ioprio_set` (`low` est « best-effort » 7, `idle` la classe « idle ») sur chaque thread de Tazel, dont hérite un programme ; sous macOS `setiopolicy_np` (utility, throttled) ; sous Windows la classe de priorité (inférieure à la normale, inactive), dont hérite un processus enfant. Là où elle ne peut pas être réglée, le build dit pourquoi et continue |
| `--local-resources Name=Value[,...]` | build, run, test, coverage, dump | ce que les actions locales peuvent utiliser à la fois, lu comme `--dotnet-settings` (`=`, `:` ou une espace avant, séparé par des virgules, répétable, `\,` pour une virgule, le dernier d'un nom l'emportant, après `local-resources` de `tazel_options.txt`). Les noms respectent la casse : `CPU`, `Memory`, ou une ressource qu'une cible déclare (`GPU`, `License.IntelCompiler`). Une valeur est un nombre (une taille avec `B`, `K`, `M`, `G` ou `T` pour `Memory`), ou `host-cpus`, `host-cores` (physiques) ou `host-ram`, suivi au besoin de `-<number>` ou `*<number>`, arrondi vers le bas ; moins de 1 est une erreur. Ces noms lisent ce que Tazel reçoit : le quota du cgroup sous Linux, la limite du Job Object sous Windows. Par défaut : `CPU=host-cpus`, `Memory=host-ram*0.67` ; une ressource non donnée est illimitée. Chaque action locale prend un `CPU` ; il ne s'exécute donc pas plus de `CPU` actions à la fois, et `--jobs` les plafonne toujours. Un test prend ce que déclarent ses `Resources` (un `CPU` par défaut) et ne démarre que lorsque tout est libre ; un test qui demande plus qu'une limite entière est une erreur avant toute construction. `tazel dump --executor` montre chaque limite et son origine |
| `--working-set <path>[,...]` | build, run, test, coverage | ce sur quoi vous travaillez : des chemins sous la racine du module, ou `auto` pour les paquets que demande la commande. Focus Celeste ne garde alors en mémoire que la partie du graphe que des modifications à cet endroit peuvent changer. Répétable, après `working-set` de `tazel_options.txt` ; une valeur vide (`--working-set=`) annule tout ce qui précède. Sans effet pour l'instant : le daemon garde tout le graphe en mémoire |
| `--working-set-strict` | build, run, test, coverage | avec `--working-set` : une modification en dehors, dont dépend la partie retirée, fait échouer le build au lieu de charger de nouveau le graphe |
| `--source-digests`, `--nosource-digests` | build, run, test, coverage | si Clang écrit une empreinte de chaque source dans les informations de débogage, après `source-digests` de `tazel_options.txt` ; par défaut : non. Un débogueur voit par elle qu'une source n'est pas celle du programme, et avec elle un commentaire modifié fait recompiler ses fichiers. Là où Clang ne peut pas l'omettre, ce que Tazel essaie une fois, elle reste. GCC n'en écrit pas |
| `--cpu-load-scheduling` | build, run, test, coverage | une action locale démarre quand la charge mesurée des processeurs lui laisse de la place sous le `CPU` de `--local-resources` : les processeurs occupés en moyenne sur cinq secondes, relevés quatre fois par seconde, plus les actions démarrées pendant la dernière seconde, que la charge ne montre pas encore. Quand rien ne s'exécute, une action démarre toujours. Mesurée sous Linux (`/proc/stat`) et Windows ; ailleurs, le build dit qu'elle ne fait rien. `--jobs` plafonne toujours le nombre |
| `--memory-load-scheduling` | build, run, test, coverage | la même chose selon la mémoire utilisée sur la machine (MemTotal moins MemAvailable sous Linux), sous le `Memory` de `--local-resources` |
| `--keep-going` | build, run, test | continuer avec ce qui ne dépend pas d'une action en échec |
| `--recompile` | build, run, test, coverage | recompiler toutes les sources ([plus bas](#recompile-et-nocache)) |
| `--nocache` | build, run, test, coverage | exécuter toutes les actions et tous les tests, sans lire ni écrire de cache |
| `--feature <name>`, `--nofeature <name>` | build, run, test | activer ou désactiver une fonctionnalité de la chaîne d'outils pour toutes les cibles |
| `--compiler-options <option>` | build, run, test | tous les fichiers C, C++, Objective-C et Objective-C++ |
| `--c-compiler-options <option>` | build, run, test | les fichiers .c et .m |
| `--cpp-compiler-options <option>` | build, run, test | les fichiers .cpp, .cc, .cxx et .mm |
| `--linker-options <option>` | build, run, test | toutes les éditions de liens |
| `--zig-compiler-options <option>` | build, run, test | toutes les commandes zig |
| `--//pkg:name=value`, `--//pkg:name:value`, `--//pkg:name`, `--no//pkg:name`, `--@dep//pkg:name=value` | build, run, test, coverage, cquery, aquery, ide, toolchain which | un réglage de build déclaré dans un `BUILD.csx` ([Fichiers de projet](project-files_fr-FR.md#réglages-de-build)) ; ne prend jamais une valeur séparée par une espace |
| `--remote-cache <url>` | build, run, test, coverage | le cache distant de cette commande, à la place de celui de `MODULE.csx` ([Cache distant](remote-cache_fr-FR.md)) |
| `--remote-executor <url>` | build, run, test, coverage | l'exécuteur REAPI de cette commande, à la place de celui de `MODULE.csx` |
| `--noremote` | build, run, test, coverage | ni cache distant ni exécuteur distant |
| `--remote-download-outputs all\|toplevel` | build, run, test, coverage | quelles sorties des actions distantes viennent sur cette machine ; `toplevel` par défaut |
| `--remote-jobs <n>` | build, run, test, coverage | combien d'actions s'exécutent à distance à la fois ; 64 par défaut |
| `--test-arg <argument>` | test, coverage | un argument après les `Arguments` de chaque test ; répétable |
| `--test-env NAME=value`, `--test-env NAME` | test, coverage | une variable pour tous les tests, définie après les `EnvironmentVariables` de la cible ; `NAME` seul transmet la valeur qu'a Tazel, et rien quand Tazel n'en a pas. Les variables que Tazel définit pour un test (`TEST_TMPDIR`, `HOME`, les variables de répartition et les autres) sont refusées |
| `--test-filter <pattern>` | test, coverage | donné à chaque test comme `TESTBRIDGE_TEST_ONLY`, comme le fait Bazel ; les lanceurs qui la lisent (GoogleTest, Catch3) n'exécutent que les cas correspondants |
| `--test-timeout <seconds>` | test, coverage | un seul délai pour tous les tests, leur propre `Timeout` compris ; ou quatre, séparés par des virgules, pour les tests small, medium, large et enormous sans `Timeout`, avec `-1` pour la valeur par défaut d'une taille |
| `--local-test-jobs <n>` | test, coverage | combien de tests s'exécutent à la fois sur cette machine, indépendamment de `--jobs`, qui compte les actions de build ; un test marqué `exclusive` s'exécute toujours seul |
| `--runs-per-test <n>` | test, coverage | chaque test s'exécute `n` fois (1 à 1000), et aucun ne vient du cache ; un test dont les exécutions divergent est signalé `FLAKY (runs disagree)` et échoue, avec le résultat de chaque exécution dans son journal |
| `--since <commit>` | build, test, coverage, query | seulement les cibles qu'un changement depuis le commit peut toucher ; voir [Seulement ce qui a changé](#seulement-ce-qui-a-changé) |
| `--print-command` | run | construit le programme et dit comment le lancer, sans le lancer |
| `--flaky-test-attempts <n>\|default` | test, coverage | combien d'essais a chaque test avant d'échouer (1 à 10), comme `--flaky_test_attempts` de Bazel ; `default` en donne trois à un test marqué `Flaky` et un aux autres. Un test qui réussit à un essai ultérieur est signalé `FLAKY` et réussit |
| `--test-output summary\|errors\|all\|streamed` | test, coverage | quels journaux de tests sont affichés : aucun, ceux des tests en échec (par défaut), tous, ou chaque ligne à mesure qu'elle arrive, les tests s'exécutant un par un |
| `--test-summary short\|terse\|detailed\|none` | test, coverage | le tableau après les tests : une ligne par test (par défaut), des lignes seulement pour les tests qui n'ont pas réussi, toutes les lignes avec le fichier qui garde leur journal, ou pas de tableau |
| `--test-keep-going`, `--notest-keep-going` | test, coverage | si des tests démarrent encore après l'échec de l'un d'eux ; par défaut oui. Avec `--notest-keep-going`, les tests non démarrés sont signalés `NOT RUN` ; la dernière des deux options l'emporte |
| `--cache-test-results auto\|yes\|no`, `--nocache-test-results` | test, coverage | quand une réussite antérieure tient lieu d'exécution : `auto` (par défaut) sauf si le test est marqué `no-cache` ou que `--runs-per-test` demande des exécutions ; `yes` aussi pour des exécutions répétées ; `no` jamais, en gardant les réussites enregistrées comme le fait `--nocache`. `--nocache-test-results` équivaut à `no` ; la dernière des deux l'emporte |
| `--test-failed-first` | test, coverage | les tests dont la dernière exécution dans cette configuration a échoué démarrent en premier, les autres ensuite |
| `--test-only-failed` | test, coverage | seulement les tests dont la dernière exécution dans cette configuration a échoué ; un test qui réussit de nouveau quitte la liste. Elle est gardée dans `.tazel/state.sqlite3`, avec les réussites enregistrées |
| `--test-tag-filters <tags>` | test, coverage | des marques séparées par des virgules, comme `--test_tag_filters` de Bazel : un test s'exécute quand il a l'une des marques données sans `-` (ou n'importe laquelle s'il n'y en a pas), et aucune de celles données avec `-` |
| `--test-size-filters <sizes>` | test, coverage | `small`, `medium`, `large`, `enormous`, séparés par des virgules, comme `--test_size_filters` de Bazel : un test s'exécute quand sa `TestSize` est l'une de celles données sans `-` (ou n'importe laquelle s'il n'y en a pas), et aucune de celles données avec `-` |
| `--remote-required` | build, run, test, coverage | rien ne s'exécute sur cette machine : une action qui le ferait est `error[E0512]` |
| `--remote-instance-name <name>` | build, run, test, coverage | le nom d'instance REAPI du cache et de l'exécuteur, à la place d'`Instance` de MODULE.csx |
| `--remote-header Name=Value` | build, run, test, coverage | un en-tête envoyé au cache distant et à l'exécuteur ; répétable. `--remote-cache-header` en envoie un au cache seul, `--remote-exec-header` à l'exécuteur seul. Les noms sont faits de lettres, de chiffres, de `-`, `_` et `.`, envoyés en minuscules ; `authorization` (le `Token` de MODULE.csx), `grpc-*`, `*-bin` et les en-têtes que Tazel définit sont refusés |
| `--remote-timeout <seconds>` | build, run, test, coverage | le délai d'un appel, de 1 à 86400 secondes (`30` ou `30s`) ; sans elle, 60 secondes pour un appel REAPI ou Redis et 5 minutes pour une requête HTTP ou un appel S3 |
| `--remote-accept-cached`, `--noremote-accept-cached` | build, run, test, coverage | si des résultats sont lus dans le cache distant ; la dernière des deux l'emporte. Elles n'activent jamais ce que désactive `Read = false` de MODULE.csx |
| `--remote-upload-local-results`, `--noremote-upload-local-results` | build, run, test, coverage | si des résultats sont écrits dans le cache distant ; la dernière des deux l'emporte. Elles n'activent jamais ce que MODULE.csx laisse désactivé (`Write` est false par défaut) |
| `--remote-retries <n>` | build, run, test, coverage | combien de fois de plus est tentée une exécution distante qui a échoué du fait du serveur (indisponible, à court de ressources, un résultat qui n'est pas celui demandé), de 0 à 10 ; 2 par défaut. Les attentes partent d'une demi-seconde et quadruplent, dix secondes au plus |
| `--remote-local-fallback`, `--noremote-local-fallback` | build, run, test, coverage | si une action dont toutes les exécutions distantes ont échoué s'exécute ici ; par défaut oui. Avec `--noremote-local-fallback`, elle échoue, comme le ferait une action locale. `--remote-required` refuse toujours toute exécution locale |
| `--remote-cache-compression`, `--noremote-cache-compression` | build, run, test, coverage | si les blobs trop grands pour un lot voyagent compressés avec zstd (`compressed-blobs/zstd/`) quand le serveur REAPI offre zstd ; par défaut oui, et la dernière des deux l'emporte. Les blobs en lot et les caches HTTP, S3 et Redis voyagent toujours tels quels. Les empreintes sont toujours celles des octets non compressés, et le SHA-256 de chaque téléchargement est toujours vérifié |
| `--remote-default-exec-properties name=value` | build, run, test, coverage | une propriété de plateforme de toutes les actions distantes, après celles que la plateforme définit (ses contraintes, `ExecProperties`, `OSFamily`, `ISA`), qui l'emportent ; répétable |
| `--remote-max-connections <n>` | build, run, test, coverage | le nombre maximal de connexions à un même serveur distant, de 1 à 1024 |
| `--remote-proxy <url>` | build, run, test, coverage | un proxy `http://` ou `https://` pour le cache distant et l'exécuteur, ou `unix:/path`, le socket d'un proxy de cette machine par lequel passent toutes les connexions (pas pour `s3://`) ; Redis ne prend pas de proxy |
| `--remote-print-execution-messages failure\|success\|all` | build, run, test, coverage | de quelles exécutions sont affichés les messages de l'exécuteur ; `failure` par défaut, comme Bazel |

Avant la 0.8.0, quatre de ces options avaient d'autres noms : `--no-cache` (maintenant `--nocache`), `--no-remote`
(`--noremote`), `--no-feature` (`--nofeature`) et `--remote-download` (`--remote-download-outputs`). Les anciens noms
fonctionnent encore, avec un avertissement, jusqu'à leur suppression dans Tazel 1.0.0.

Les options des compilateurs et de l'éditeur de liens viennent après les réglages de la cible ; la ligne de commande l'emporte
donc là où le compilateur retient la dernière option, et elles font partie de la clé de chaque action.

La plateforme vient de `--platform`, sinon de `tazel_options.txt`, sinon c'est celle de cette machine. `--jobs` et `--keep-going`
l'emportent sur `Execution` de `MODULE.csx`.

## Vérifier les caches

`tazel cache validate` range les enregistrements d'actions de `.tazel/state.sqlite3` en valides, périmés et abîmés. Un
enregistrement périmé nomme une entrée qui a changé : c'est ainsi que les builds trouvent ce qu'il faut exécuter, ce n'est pas un
défaut. Un enregistrement abîmé ne nomme pas sa propre sortie, ou cette sortie a disparu ou changé alors que toutes les entrées
sont telles qu'enregistrées, ce qui veut dire que quelque chose a touché au fichier à l'insu de Tazel. L'index entier est abîmé
quand il ne s'ouvre pas comme SQLite ou qu'il a un schéma que ce Tazel ne lit pas. Un résultat de test sans son journal et un
fichier de projet compilé dont les métadonnées ne se lisent pas sont abîmés aussi ; chacun est un `error[E0508]`, et la commande se
termine avec 1. `tazel cache repair` supprime ce qui est abîmé, les fichiers que des écritures ont laissés inachevés, les fichiers
`*.action` de Tazel 0.5.0 et antérieurs et les fichiers `testlogs/.passed/` de la 0.7.0 et antérieures, et le build suivant les
refait ; la commande garde les enregistrements périmés et les sorties.

Un build qui trouve un index d'un autre schéma, ou un fichier qui n'est pas une base de données, le remplace par un index vide et le
dit : chaque action s'exécute une fois, et rien d'autre dans `.tazel` n'est touché. `--nocache` ne lit ni n'écrit l'index. `repair`
prend le verrou d'état du module ; il attend donc un build en cours.

### Le verrou d'état

Les commandes qui écrivent dans le `.tazel/` d'un module tiennent un verrou du système dessus : `build`, `test`, `coverage`, `run`
(jusqu'au démarrage du programme), `clean` (pas `--dry-run`), `fetch`, `vendor`, `package` et `cache repair`. Une deuxième sur le
même module dit quel processus tient le verrou (`another tazel (pid 4242, tazel build, since ...) is writing .../.tazel; waiting for
it to finish`) et attend ; Ctrl+C arrête l'attente. Le verrou est `$TAZEL_HOME/Locks/state-<key>.lock`, où `<key>` est formé des 16
premiers chiffres hexadécimaux du SHA-256 du chemin canonique de la racine du module. C'est un verrou du système (`flock` sous Unix,
un mode de partage sous Windows), que le système libère quand le processus se termine : un Tazel qui plante ne le laisse donc jamais
pris. Les commandes qui ne font que lire (`query`, `log`, `trace`, `cache validate`, `trash list`) ne prennent pas de verrou.

Avec `--remote`, les deux commandes lisent `MODULE.csx`. `validate` demande au cache distant une clé qu'aucune action n'a : un 404
veut dire qu'il est joignable et qu'il admet cette machine ; une erreur ou l'absence de réponse termine avec 1. Un cache REAPI
(`grpcs://`, `grpc://`, `grpc+unix://`) est d'abord interrogé sur ses capacités et doit accepter les empreintes SHA-256, et les
écritures dans le cache d'actions quand `Write` est true ; la ligne affichée nomme les versions de l'API, la compression et s'il
exécute. Un exécuteur distant de `Execution.Remote` doit exécuter des actions avec des empreintes SHA-256. Une `SigningKey`
accompagnée d'une `PublicKey` doit signer ce que la `PublicKey` valide. `repair --remote`, pour un cache qui accepte les écritures,
planifie `//...` pour la plateforme de cette machine en mode debug et stocke de nouveau chaque résultat dont l'enregistrement local
est valide et que le cache n'a pas, ou a sans une signature que la `PublicKey` accepte ; les caches HTTP ne savent pas supprimer, et
rien n'y est donc supprimé.

## Recompile et nocache

| | par défaut | `--recompile` | `--nocache` |
| --- | --- | --- | --- |
| compiler (famille C), compiler et lier (zig) | quand quelque chose a changé | toujours | toujours |
| lier, archiver | quand quelque chose a changé | quand un objet est ressorti différent | toujours |
| étapes de plugins et étapes personnalisées | quand quelque chose a changé | quand quelque chose a changé | toujours |
| lectures des caches d'actions local et distant | selon la configuration | aucune pour les compilations | aucune |
| écritures dans le cache d'actions | selon la configuration | selon la configuration | aucune |
| résultats des tests | selon la configuration | selon la configuration | ni lus, ni écrits |

Aucune des deux options ne supprime un cache, ne change `--jobs` ni ne change une clé : un enregistrement écrit auparavant est gardé,
et le build suivant le compare aux fichiers, comme il compare chaque enregistrement. Avec les deux, `--nocache` vaut. Un test qui
échoue sous `--nocache` garde la réussite enregistrée avant lui, puisque `--nocache` n'écrit ni ne supprime d'enregistrements. La
marque `no-cache` d'un test garde son sens. Les modules téléchargés le sont comme toujours.

zig garde ce qu'il a compilé dans un cache à lui : une action zig forcée s'exécute avec un cache vide dans `.tazel/forced/`, supprimé
ensuite, et compile donc vraiment ; le cache global de zig, celui de sa bibliothèque standard et de la libc, est gardé. Un compilateur
qui a son propre cache, comme ccache derrière `cc`, n'est pas contourné.

## Formats des messages

`--message-format` choisit la façon dont Tazel affiche ses messages. `--color` et `--progress` ne changent que `rich-stdio` ;
`--quiet` supprime les lignes d'état (`status` et `success`) dans tous les formats. Ce qu'une commande affiche comme résultat, par
exemple les étiquettes de `tazel query`, est un message `output`.

- `rich-stdio` : des couleurs, des tableaux et des dessins des problèmes, faits avec Spectre.Console pour un terminal.
- `script-friendly-stdio` : des lignes simples pour les scripts et les journaux. Un message est une ligne qui commence par un mot
  fixe, et les lignes qu'il porte (la sortie d'un compilateur, le journal d'un test, et les lignes `command:`, `help:` et `here:` du
  tableau ci-dessous) la suivent, en retrait de deux espaces. Pas de couleurs, de cadres ni d'emoji, et rien n'est coupé. Un message
  `output` est affiché tel quel ; un tableau est séparé par des tabulations, son en-tête d'abord.

  | Message | Ligne |
  | --- | --- |
  | `status` | `INFO <text>` |
  | `action` | `DONE <description>` |
  | `action-failed` | `FAILED <description>`, puis `command: <command line>` |
  | `error` | `error[<code>]: <message>`, puis `help: <help>` |
  | `diagnostic` | `error[<code>]: <file>:<line>:<column>: <message>`, puis `here: <label>` et `help: <help>` |
  | `warning` | `warning: <message>` |
  | `success` | `SUCCESS <message>` |
  | `test-plan` | `INFO tests to run or to look up: <nombre>` |
  | `test-started` | `STARTED <étiquette>` |
  | `program` | `directory: <répertoire>`, `environment: <NOM=valeur>` pour chaque variable, `command: <ligne de commande>` |
  | `test` | `PASSED`, `CACHED`, `FAILED`, `TIMED-OUT`, `FLAKY`, `FLAKY-FAILED`, `NOT-BUILT`, `BUILT-NOT-TESTED` ou `NOT-RUN`, puis `<label> <seconds> s` |
  | `test-summary` | `TESTS <passed> passed, <failed> failed, <total> in all` |
  | `test-log` | `LOG <label>` |
  | `explanation` | `<code> <title> (<file>)` |

- `jsonl` et `xml` : pour les programmes. [Messages pour les programmes](messages_fr-FR.md) donne chaque genre de message avec ses champs, et ce qui
  peut changer.

## Builds, tests et exécutions

Chaque action est une commande lancée directement, sans shell, à la racine du module, avec un petit environnement : `PATH`, le
répertoire temporaire, `HOME`, les variables des SDK de macOS et de Windows, et `LC_ALL=C`. Chaque action a un enregistrement dans
`.tazel/state.sqlite3` ; elle n'est relancée que si le contenu de sa ligne de commande, de son environnement, d'une entrée ou d'une
sortie a changé. Les en-têtes qu'une compilation a lus viennent de son fichier de dépendances. Quand un fichier est enregistré pendant
qu'une action le lit, la construction le dit et ne garde aucun enregistrement de cette action ; la suivante la relance donc.

Les programmes comptent aussi : le compilateur, l'archiveur, et l'éditeur de liens qu'un compilateur lance. Une autre version sous
le même chemin, telle qu'un gestionnaire de paquets l'installe, fait compiler et lier de nouveau. Un programme se distingue d'une
autre version de lui-même par son fichier et par ce qu'il répond à `--version` ; la même version installée de nouveau ne change donc
rien. Un programme qui charge une autre construction d'une bibliothèque sous la même version n'est pas remarqué ; `tazel clean` aide
alors.

Les sorties vont dans `.tazel/out/<platform>-<mode>/<fingerprint>/`. L'empreinte est formée de 16 chiffres hexadécimaux du SHA-256 de
ce qui, sur la ligne de commande, change les sorties : la plateforme, le mode, la couverture, les fonctionnalités activées et
désactivées, et les listes d'options (`--compiler-options` et les autres). `--jobs`, `--keep-going`, `--recompile` et `--nocache` ne la
changent pas. Un build avec d'autres fonctionnalités ou options écrit donc à côté du précédent et non par-dessus, et en revenant en
arrière on retrouve les anciennes sorties à jour. `.tazel/out/<platform>-<mode>/current` pointe vers la configuration du dernier build
réussi de cette plateforme et de ce mode : un lien symbolique sous Unix, remplacé de façon atomique, et une jonction de répertoire sous
Windows. Il est là pour les personnes et les scripts, par exemple `.tazel/out/linux-amd64-debug/current/app`. Une action qui lit ou
écrit un chemin passant par lui est une erreur, et là où le système de fichiers ne fait pas de liens, le build affiche le vrai
répertoire à la place. `tazel clean` supprime toutes les configurations.

Seuls les produits finaux s'y trouvent : les programmes, les bibliothèques, les sorties des étapes, et les runfiles, les journaux des
tests et le rapport de couverture de la configuration. Chaque compilation a son propre répertoire privé,
`.tazel/build/<platform>-<mode>/actions/<action-id>/`, avec le fichier objet dans `out/`, le fichier de dépendances dans `deps/` et,
dans `logs/output.txt`, la ligne de commande, le code de sortie et la sortie de sa dernière exécution. L'ActionId est le SHA-256 de
l'étiquette de la cible, du genre de l'action et du chemin logique de l'objet dans la configuration : il reste donc le même quand les
sources changent, et diffère entre les configurations. Rien en dehors de Tazel ne lit ces répertoires, et une action ne lit l'objet
d'une autre que par l'édition de liens ou l'archive qui le déclare.

Entre les commandes, Tazel garde les actions du module sous forme d'un graphe Cadre Celeste dans `.tazel/graph/graph.sqlite3`. Une
action y dépend de sa ligne de commande, de son répertoire et de son environnement, des actions qu'elle lit, et de chaque fichier
qu'elle a lu (ses entrées et les en-têtes que nomme son fichier de dépendances) ou écrit, ainsi que des programmes qui ont fait ses sorties. Un fichier est vérifié par sa marque, et lu
seulement quand la marque a bougé : la taille et la date de modification partout et, sous Linux et Windows, aussi la date de changement
et l'identité (périphérique et inode, volume et index du fichier), si bien que `cp -p`, `touch -r` ou un fichier remplacé par un autre
sont remarqués aussi. Un fichier modifié dans les deux secondes précédant sa vérification est lu la fois suivante, quoi que dise sa
marque. Une action dont aucune dépendance n'a changé est à jour sans qu'un fichier soit lu, et le build dit combien il y en avait. Une
action relancée qui écrit les mêmes octets ne change rien au-dessus d'elle : une édition de liens après un objet identique ne
s'exécute donc pas. Là où le graphe ne connaît pas une action, l'enregistrement de `.tazel/state.sqlite3` décide comme avant.
`--nocache` et un module sans cache local ne lisent ni n'écrivent le graphe, et `tazel clean` le supprime. Un graphe d'un autre Tazel,
ou qui ne s'ouvre pas, est remplacé par un graphe vide, avec une ligne d'état. Une action qu'aucune commande n'a demandée en 30 jours
quitte le graphe quand il est enregistré, avec sa clé et les fichiers dont elle seule dépendait ; les actions d'autres configurations et
de cibles supprimées ne s'accumulent donc pas. `tazel dump --cadre-celeste=summary|count|deps|rdeps|value` montre ce graphe tel que le
dernier build l'a enregistré, réduit par `--filter` aux clés de nœuds que l'expression reconnaît (`action:`, `actionkey:`, `file:`) ;
`funcgraph` et les vues `active-dirs` disent que le graphe des builds ne garde pas encore de tels nœuds.

Avant qu'une action s'exécute, le build vérifie ses sorties. Deux actions qui écrivent le même fichier, deux sorties dont les chemins ne
diffèrent que par la casse (sur tous les hôtes, pour qu'un module se construise partout de la même façon), et une sortie à l'intérieur
d'une autre sont chacune une erreur qui nomme les deux actions, et rien ne s'exécute.

Un test s'exécute dans son répertoire de runfiles, `<program>.runfiles`, où ses `RuntimeData` sont à leur chemin dans le module. Son
environnement est `PATH`, ses `InheritedEnvironmentVariables`, `TEST_TMPDIR`, `TEST_SRCDIR`, `TEST_TARGET`, les variables de répartition,
`XML_OUTPUT_FILE`, `BAZEL_TEST=1` et ses `EnvironmentVariables`. Les frameworks connaissent ces deux noms par Bazel : GoogleTest et Catch3
écrivent leurs cas dans ce fichier, en XML JUnit, et ne lancent que leur part. Son journal est `testlogs/<key>/test.log` dans le répertoire de la configuration, à côté d'un fichier
`label` ; la clé est l'étiquette rendue lisible, suivie de 16 chiffres hexadécimaux du SHA-256 de l'étiquette : `//a_b:c` et `//a:b_c`
n'en partagent donc jamais une. `tazel log what-ran` liste les exécutions de toutes les configurations et les actions du dernier build,
de la plus récente à la plus ancienne. `waited` dit combien de temps l'une d'elles était prête et a attendu : une action, l'une des
places de `--jobs` ou la charge avec `--cpu-load-scheduling` et `--memory-load-scheduling` ; un test, l'une des places de
`--local-test-jobs` et ses `Resources`. Un test marqué `exclusive` s'exécute seul.

Un test qui a réussi n'est pas relancé tant que ce avec quoi il s'exécute reste le même : le contenu de son programme et des
bibliothèques partagées à côté de lui, ses données, ses arguments et son environnement, sa répartition, son délai et ses nouveaux essais,
la plateforme et le mode. Il apparaît comme `PASSED (cached)` avec le journal de sa dernière exécution. Un test marqué `no-cache`
s'exécute chaque fois, une réussite instable n'est pas retenue, et `tazel coverage` lance tous les tests.

`tazel run` lance le programme dans son répertoire de runfiles avec l'environnement de Tazel et les `EnvironmentVariables` du programme,
ses `Arguments` et ce qui suit `--`, et renvoie son code de sortie. Avec `--print-command`,
il construit le programme et affiche son répertoire, sa commande et les variables qu'il reçoit en plus de celles de Tazel,
pour qu'un IDE puisse le lancer dans son débogueur. Avec `--message-format=jsonl`, c'est un
[message `program`](messages_fr-FR.md#genres-et-champs).

## tazel_settings.txt

`tazel_settings.txt` remplace à la fois `tazel_options.txt` et `tazel_envs.txt` avec la syntaxe INI de Tazel (`Canonique.Tazel.INI`) : booléens `True`/`False` sensibles à la casse, commentaires et sections explicites. Un commentaire commence par `#`, ou par `;` en début de ligne ; après une valeur, `;` en fait partie :

```ini
[Sandbox]
Enabled=False
Network=False

[Compilation]
Platform=linux-amd64
SourceDigests=False
WorkingSet=src/app

[Compilation.LocalResources]
CPU=host-cpus-1
Memory=host-ram*0.67

[Customize]
MessageLanguage=Auto
Color=Auto
Progress=Auto
Verbose=False
Quiet=False

[DotNET]                # couche utilisateur ($TAZEL_HOME/User/tazel_settings.txt) uniquement
GCHeapHardLimit=512M
GCSettings.LatencyMode=Interactive

[Daemon]                # couche utilisateur uniquement
AutoStart=True
CompileOnSave=False
IdleMinutes=180
MaxHeap=2G

[Trash]                 # couche utilisateur uniquement
MaxAge=30
MaxSize=10240M

[SetShellOutputs]       # couche utilisateur uniquement ; aussi .OnlyUnix, .OnlyLinux, .OnlyMacOS, .OnlyWindows
GitRev="git rev-parse --short HEAD"

[SetEnvironment]
ExampleVersion="0.1.0"
ExampleRev.GetShellOutput=GitRev
```

- **Important — `[SetEnvironment]` ne définit PAS des variables d'environnement shell/OS :** les entrées de `[SetEnvironment]` définissent des valeurs de script Tazel lues exclusivement par `GetEnvironment.From("<Name>")` dans `MODULE.csx` et `BUILD.csx`. Elles ne sont **jamais** exportées comme variables d'environnement du système ou du shell (`Environment.GetEnvironmentVariable`, `getenv`, `$VAR` dans les shells, compilateurs, tests ou processus enfants). Pour passer de vraies variables d'environnement OS à un test ou programme, utilisez `EnvironmentVariables` dans `BUILD.csx` ou `--test-env`.
- **Sections réservées à l'utilisateur :** `[DotNET]`, `[Daemon]`, `[Trash]` et `[SetShellOutputs*]` ne sont autorisées que dans `$TAZEL_HOME/User/tazel_settings.txt` et sont refusées dans les couches projet ou répertoire afin qu'un dépôt non fiable ne puisse ni modifier les limites du runtime/daemon ni exécuter de commandes shell sur l'hôte.
- **Couches :** de la plus basse à la plus haute : `$TAZEL_HOME/User/tazel_settings.txt`, répertoires parents, `$TAZEL_HOME/Projects/<key>/tazel_settings.txt`, et répertoire courant. `[Sandbox] Enabled=True` activé dans une couche ne peut être désactivé par une couche supérieure. `[DotNET]` est pré-lu par le client natif avant le démarrage du CLR afin que `GCHeapHardLimit` prenne effet.
- **Tailles :** `B`, `K`, `M`, `G` ou `T` suivent le nombre (des Kio et au-delà), et un nombre seul est en octets.
  `trash-max-size` était en Mio : `trash-max-size: 10240` devient `MaxSize=10240M` ; `[Trash] MaxSize` vaut `0` ou au moins `1M`.
- **Gestion en ligne de commande :**

```text
tazel settings validate [<file>] [--user | --project | --local]
tazel settings what-is <section | Section.Key>
tazel settings get [<section | Section.Key>] [--user | --project | --local]
tazel settings edit <section> --properties=Key=Value[,+Key=Value,-Key,-Key=Value] [--user | --project]
tazel settings delete <section | Section.Key> [--user | --project]
```

## tazel_options.txt (ancien format)

```text
# comment
<# comment #>
sandboxing-with-microvm: false;
microvm-network: false;
microvm-memory: 2048;     # MiB, or "auto"
microvm-cpus: "auto";
platform: linux-amd64;
dotnet-settings: [ "GCHeapHardLimit=512M" 'GCSettings.LatencyMode=Interactive' ];
local-resources: [ "CPU=host-cpus-1" "Memory=48G" ];
source-digests: false;    # true: a debugger sees that a source has changed
start-daemon: true;       # only in $TAZEL_HOME/User/tazel_options.txt
trash-max-age: 30;        # days; only in $TAZEL_HOME/User/tazel_options.txt
trash-max-size: 10240;    # MiB; only in $TAZEL_HOME/User/tazel_options.txt
```

`trash-max-age` et `trash-max-size` règlent le nettoyage automatique de la corbeille. Après un `build`, `run`, `test`, `coverage`,
`fetch` ou `vendor` réussi, au plus une fois par jour et seulement quand aucun autre Tazel ne nettoie, Tazel supprime de la corbeille les
entrées de plus de `trash-max-age` jours, puis les plus anciennes tant que la corbeille contient plus de `trash-max-size` Mio. Ce
nettoyage ne change jamais le résultat de la commande. Seul le fichier de l'utilisateur peut définir ces deux options ; un projet qui
les définit est refusé.

La configuration vient par couches, de la plus basse à la plus haute : celle de l'utilisateur (`$TAZEL_HOME/User/`), chaque répertoire
au-dessus du répertoire courant, le plus éloigné d'abord, les réglages de cette machine pour le projet (`$TAZEL_HOME/Projects/<key>/`,
hors du module), et le répertoire courant ; la ligne de commande est au-dessus de toutes. Chaque option vient de la couche la plus haute
qui la définit, un `false` ou un `auto` explicite autant qu'une autre valeur ; `dotnet-settings` et `local-resources` fusionnent nom par
nom ; un bac à sable demandé dans une couche quelconque reste demandé. La clé du projet est le chemin canonique de la racine du module
rendu lisible (`-home-ada-src--app`), suivi des 16 premiers chiffres hexadécimaux de son SHA-256 : tous les répertoires d'un module en
partagent donc une, et `identity.txt` dans son répertoire contient cette racine ; un répertoire d'une autre racine à cet endroit est
refusé.

`tazel_custom.txt` suit les mêmes couches, une commande d'une couche plus haute remplaçant celle du même nom. `tazel_envs.txt` aussi, pour
le module principal seulement, autour de sa racine ; un module dont il dépend ne prend que son propre fichier.

```text
tazel options validate [--user | --project | --local]
tazel options get <setting> [--user | --project | --local]
tazel options what-is <setting>
tazel options update <setting> <value> [--user | --project] [--create]
tazel custom-cmds validate [--user | --project | --local]
tazel envs validate [--user | --project | --local]
```

`validate` lit chaque couche, ou celle que nomme une option, et n'exécute rien. `get` affiche la valeur qui vaut et le fichier dont elle
vient. `update` remplace la valeur à sa place, ou ajoute l'entrée, et garde le reste du fichier, commentaires compris ; la commande écrit
à côté du fichier et le met en place sous un verrou, demande `--create` pour un fichier qui n'existe pas, et vous laisse modifier une
option définie dans un `.if` ou dans un fichier inclus.

Avec `sandboxing-with-microvm: true`, `tazel custom` s'exécute dans la [MicroVM](microvm_fr-FR.md). Les autres commandes qui exécuteraient
ce qu'apporte un projet, comme `build`, `run`, `test` et `package`, ne le peuvent pas encore, et s'arrêtent plutôt que de l'exécuter sur
cette machine.

## Le runtime .NET de Tazel

`--dotnet-settings` et `dotnet-settings: [ ... ];` de `tazel_options.txt` règlent le runtime .NET du processus Tazel qui exécute la
commande, et rien d'autre : ni ce qu'il construit, teste ou lance, ni `--jobs`. Un réglage non donné est laissé à .NET ; rien n'est gardé
pour une commande ultérieure.

```text
tazel build //... --dotnet-settings=GCHeapHardLimit=512M,GCSettings.LatencyMode=Interactive
tazel build //... --dotnet-settings GCHeapHardLimit=512M --dotnet-settings:ThreadPool.MinWorkerThreads=8
tazel dotnet get GCHeapHardLimit
tazel dotnet what-is CLI
```

| Réglage | Valeur |
| --- | --- |
| `GCHeapHardLimit`, `GCHeapHardLimitSOH`, `GCHeapHardLimitLOH`, `GCHeapHardLimitPOH` | des octets, avec `B`, `K`, `M`, `G` ou `T` (Kio et au-delà) |
| `GCHeapHardLimitPercent`, `GCHeapHardLimitSOHPercent`, `GCHeapHardLimitLOHPercent`, `GCHeapHardLimitPOHPercent` | un pourcentage entier |
| `GCSettings.LatencyMode` | `Batch`, `Interactive`, `LowLatency` ou `SustainedLowLatency` |
| `ThreadPool.MinWorkerThreads`, `ThreadPool.MaxWorkerThreads`, `ThreadPool.MinCompletionPortThreads`, `ThreadPool.MaxCompletionPortThreads` | un nombre entier |

- Une entrée est coupée à son premier `=`. L'option prend `=`, `:` ou une espace avant sa valeur, une liste séparée par des virgules sous
  chaque forme, et se répète ; `\,` est une virgule d'une valeur. Les réglages du fichier viennent d'abord, ceux de la ligne de commande
  ensuite, et le dernier d'un nom l'emporte.
- L'ensemble est vérifié avant que quoi que ce soit en soit appliqué. Deux façons de dire une même limite sont refusées, sans qu'aucune
  soit ignorée : `GCHeapHardLimit` avec `GCHeapHardLimitPercent`, une limite du tas entier avec des limites par tas d'objets, ou des
  limites par tas d'objets en octets et en pourcentage. Les limites par tas d'objets demandent SOH et LOH (POH peut être omis) ; leurs
  pourcentages sont chacun inférieurs à 100, et leur somme aussi. Un minimum de threads est au plus égal à leur maximum.
- Les limites du tas vont à `AppContext.SetData`, puis à `GC.RefreshMemoryLimit()` une fois ; .NET refuse une limite inférieure à ce que
  le processus a déjà réservé, et c'est `error[E0506]`, comme un mode de latence ou un nombre de threads que .NET n'accepte pas.
- `tazel dotnet get <setting>` affiche ce qu'a le processus : ce que rapporte le ramasse-miettes lui-même, ou `default` quand il ne
  rapporte rien, et pour les limites du tas la mémoire dont il dispose. `tazel dotnet what-is <term>` explique GCHeapHardLimit, RyuJIT,
  .NET, CLI (la Common Language Infrastructure), CIL, CLR, C++/CLI, C#, WorkstationGC, BackgroundGC, daemon, CTS, VES et ECMA-335, hors
  ligne.
- `tazel dotnet daemon start|restart|terminate|kill` gère le daemon .NET persistant de cette installation et de cet utilisateur.
  `terminate` laisse finir la commande en cours (en attendant jusqu'à 60 secondes) ; `kill` arrête immédiatement.

  `build`, `test` et `query` s'exécutent dans le daemon, qui garde en mémoire ce que les dernières ont appris du module, et la première d'entre
  elles le démarre. Celle-là prend un peu plus de temps, et les suivantes démarrent bien plus vite. Leur sortie et leur code de sortie sont les
  mêmes, Ctrl+C les annule (le troisième appui n'attend pas le daemon), et elles voient l'environnement et le répertoire du terminal où elles sont
  tapées.

  S'exécutent dans un processus à elles, comme toutes les autres commandes :

  - une `query`, ou une commande dans un autre module, pendant que le daemon travaille. Un `build` ou un `test` du même module dit qu'il attend.
  - une commande avec `--dotnet-settings` ou `--io-priority`, et toutes dans un module dont le `tazel_options.txt` a `dotnet-settings`.
  - une commande sous `sudo` ou `nice` : le daemon a l'utilisateur et la priorité avec lesquels il a été démarré. Ses outils ont aussi ses autres
    limites (`ulimit`, `umask`, groupe de contrôle), et non celles du terminal.

  Le daemon n'est pas démarré là où la variable `CI` vaut autre chose que `0` ou `false`, car une tâche y lance peu de commandes. `start-daemon: false;` dans
  `$TAZEL_HOME/User/tazel_options.txt` empêche durablement les commandes de le démarrer :

  ```text
  tazel options update start-daemon false --user --create
  ```

  Quand il ne démarre pas, la commande dit pourquoi et s'exécute sans lui, et aucun n'est démarré avant le lendemain. `tazel doctor` et
  `tazel log daemon` disent où il en est. Un daemon d'une autre version de Tazel est remplacé, et celui dont le Tazel est supprimé se termine.

  **Compiler à l'enregistrement :** avec `CompileOnSave=True` dans `[Daemon]`, le daemon compile quand un fichier est enregistré ; le résultat est
  donc souvent déjà là quand vous tapez `tazel build`. Il construit ce que le dernier `build` ou `test` a construit, avec les mêmes options, 300 ms
  après le dernier enregistrement.

  ```text
  tazel settings edit Daemon --properties=CompileOnSave=True --user
  ```

  - Une commande ne l'attend pas. Elle reprend les compilateurs déjà lancés pour elle, et arrête ceux dont elle n'a pas besoin.
  - Il n'affiche rien et ne lance aucun test. Ce qui échoue est essayé de nouveau par la commande suivante, qui montre les erreurs.
  - Il a la moitié des tâches simultanées d'une construction normale, et ne fait rien sur batterie.
  - Il commence après le premier `build` ou `test`, mais pas après un avec `--nocache` ou `--recompile`. `tazel log daemon` dit ce qui est
    surveillé.

  | Variable | Défaut | |
  | --- | --- | --- |
  | `TAZEL_DAEMON` | `auto` | `auto` est comme dit ci-dessus, `start` en démarre un en CI aussi et malgré `start-daemon`, `off` n'en utilise jamais |
  | `TAZEL_DAEMON_IDLE_MINUTES` | `180` | quand se termine un daemon inactif ; `0` veut dire jamais |
  | `TAZEL_DAEMON_MAX_HEAP` | `2g` | sa limite de mémoire gérée |
  | `TAZEL_DAEMON_DIR` | `$TAZEL_HOME/Daemon` | où se trouve son socket ; seul l'utilisateur peut y entrer |

## .tazelignore

```gitignore
*.tmp
**/generated/
!important.log
regex:^src/.*\.generated\.cpp$
!regex:^src/required\.generated\.cpp$
```

Un `.tazelignore` contient des règles gitignore : commentaires, `*`, `**`, `?`, `[...]`, ancrage avec `/`, un `/` final pour les
répertoires, échappements avec `\`, négation avec `!`, espaces finales supprimées sauf si elles sont échappées, la dernière règle qui
correspond décidant, et rien de ce qui est dans un répertoire ignoré n'étant repris. Un fichier vaut pour son répertoire et en dessous,
après les fichiers au-dessus de lui. `regex:` et `!regex:` prennent une expression régulière .NET sur le chemin relatif au répertoire du
fichier, avec `/` entre ses parties ; elle doit se compiler et finir en une seconde pour un chemin. Les directives `include:`, `import:`
et `pragma:` ont été supprimées dans Tazel 0.9.0 et provoquent une erreur si elles apparaissent. Une règle gitignore qui commence par
l'un de ces préfixes prend une barre oblique inverse : `\regex:name` ou `\include:name`. Un `.gitignore` n'est pas lu.

Les règles valent pour la découverte des paquets, `//...` et les autres motifs, les globs des sources et les archives des modules. Un
chemin ou une étiquette nommés explicitement ne sont jamais ignorés : un paquet que nomme `Depends` ou la ligne de commande est chargé
depuis son propre répertoire, sans chercher dans les répertoires ignorés, et les motifs le laissent toujours de côté. Les répertoires
cachés, `.tazel` parmi eux, sont écartés avant toute règle.

```text
tazel ignore validate [<file>]          # every .tazelignore of the module (or an explicit file)
tazel ignore why build/app.o            # the rule, file, and line that ignores or keeps a path
tazel ignore new --from=.gitignore      # ./.tazelignore from a gitignore file, never over one
tazel ignore add '*.log'                # appended to ./.tazelignore unless it is there already
tazel ignore delete '*.log'             # every line that is the pattern as written
```

## Outils externes

```text
tazel tool launch <name> [arguments]
TAZEL_TOOL_EXECUTABLE=bin/formatter tazel tool launch formatter --check src/
tazel tool create-wrapper <name> [-o <dir> | --output-dir <dir>]
```

`tazel tool launch` lance le programme que nomme `TAZEL_TOOL_EXECUTABLE` quand cette variable est définie, absolu ou relatif au répertoire
courant, et rien d'autre alors : une valeur vide, un fichier absent ou que cet utilisateur ne peut pas exécuter est une erreur. Sinon, la
commande lance le premier `tazel-<name>` du `PATH` que cet utilisateur peut exécuter (sous Unix par `access(X_OK)`, sous Windows par
`PATHEXT`), en sautant les entrées vides, `.`, les entrées relatives et le répertoire courant, et sans chercher ailleurs. Chaque argument
après le nom arrive à l'outil tel qu'il est écrit, y compris les arguments vides, `--` et `--help`. L'outil s'exécute comme un processus à
part, dans ce répertoire, avec cet environnement et ce terminal, et son code de sortie est celui de Tazel ; avec
`sandboxing-with-microvm`, il ne s'exécute pas. Sous Windows, un fichier batch passe par `cmd.exe` avec chaque argument entre guillemets ;
un argument qui contient `"`, `%` ou un saut de ligne est refusé, car `cmd.exe` le modifierait.

`tazel tool create-wrapper` écrit `tazel-<name>` (`tazel-<name>.bat` sous Windows) dans un répertoire existant, par défaut le répertoire
courant. Ce script lance `<name>` avec ses arguments, `exec <name> "$@"` ou `<name> %*` ; Tazel n'écrase jamais un fichier, ne lance pas le
script et ne modifie pas `PATH`. Un nom est une lettre ou un chiffre, puis des lettres, des chiffres, `.`, `_` et `-`.

## Directives des fichiers texte

`tazel_options.txt`, `tazel_custom.txt` et `tazel_envs.txt` partagent une grammaire : en plus de leurs entrées, ils acceptent des
directives, des lignes qui commencent par un point et n'ont pas besoin de `;`.

```text
.pragma once
.import <security.options.txt>
.include "config/build.options.txt"
platform: linux-amd64;
.if target_system.os == "linux" && !defined("CI")
    microvm-memory: 4096;
.elif host_system.os == "macos"
    microvm-memory: 2048;
.else
    microvm-memory: auto;
.end
```

- `.include "file"` lit un fichier à cet endroit, comme si son texte s'y trouvait ; le chemin est relatif au répertoire du fichier qui le
  nomme. `.include <file>` en lit un sous `$TAZEL_HOME/Include/Options/` (`Custom/`, `Envs/` pour les deux autres fichiers), et ne peut
  pas en sortir, ni par `..` ni par un lien. `TAZEL_HOME` est `$HOME/.Tazel`, ou `%APPDATA%\Tazel` sous Windows, quand la variable n'est
  pas définie ; définie, elle doit être un chemin absolu.
- `.import` fait la même chose, une fois : un fichier déjà lu n'est pas relu, et un fichier importé n'est pas non plus inclus de nouveau.
  `.pragma once`, au début d'un fichier, dit la même chose du fichier lui-même. Un fichier qui s'inclut lui-même autrement est une erreur
  qui montre la chaîne.
- Les chemins sont pris tels qu'écrits : ni jokers, ni URL, ni variables d'environnement ; un chemin entre guillemets n'est pas absolu. Le
  nom d'un fichier n'a pas d'importance ; `.options.txt`, `.custom.txt` et `.envs.txt` sont l'usage.
- `.if`, `.elif`, `.else` et `.end` choisissent la première branche dont la condition est vraie. Une branche non prise est lue, et ses
  fautes sont donc trouvées, mais ses inclusions ne sont pas ouvertes. Une condition accepte `true`, `false`, des chaînes dans l'une des
  trois sortes de guillemets, `==`, `!=`, `!`, `&&`, `||` et des parenthèses, et :

  | Nom | Valeur |
  | --- | --- |
  | `host_system.os`, `target_system.os` | `linux`, `windows`, `macos`, `freebsd`, `openbsd`, `dragonfly` |
  | `host_system.arch`, `target_system.arch` | `amd64` ou `aarch64`, sur tous les systèmes |
  | `host_system.abi`, `target_system.abi` | `gnu`, `musl`, `msvc` ou `default` |
  | `host_system.platform`, `target_system.platform` | le nom de la plateforme, comme le prend `--platform` |
  | `defined("NAME")` | si la variable d'environnement est définie |
  | `env("NAME")` | sa valeur, `""` quand elle n'est pas définie |

  Une condition n'exécute rien ; l'environnement est lu une fois pour toute la commande.
- `tazel_options.txt` est lu deux fois. D'abord sans les branches qui dépendent de `target_system`, ce qui choisit la plateforme :
  `--platform`, sinon le `platform` du fichier, sinon celle de cette machine. Puis tout est lu pour cette plateforme. Un `platform` dans une
  condition sur `target_system`, ou dans un fichier qu'une telle branche inclut, est une erreur.
- Les inclusions s'imbriquent sur 64 niveaux, les blocs `.if` sur 64 niveaux, et une configuration lit au plus 4 096 fichiers et 1 000 000 de
  jetons. La dernière entrée de chaque fichier peut omettre son `;`. Une erreur dans un fichier inclus est montrée dans ce fichier.

## tazel_custom.txt

```text
build-no-cache: ("tazel" 'build' `--nocache`);
fetch:
    ("cargo" "fetch")
    ("tazel" "fetch");
npm-dev-sh: s('npm dev');
build with: ("tazel" "build" <1> <2>);
```

Une commande est un nom d'un ou plusieurs mots, un deux-points, et des étapes qui s'exécutent dans l'ordre jusqu'à ce que l'une échoue.
`("program" "arg")` lance un programme directement ; `s("line")` donne une ligne au shell (CMD sous Windows, `sh` ailleurs). Les chaînes
prennent des guillemets doubles, simples ou des accents graves, et n'ont pas d'échappements. `<N>` est le Nᵉ argument après le nom, `<*>`
tous les arguments. Le nom le plus long qui convient à la ligne de commande l'emporte, et `--` termine le nom. Chaque commande finit par
`;`, que la dernière du fichier peut omettre, comme le peuvent la dernière option de `tazel_options.txt` et la dernière valeur de
`tazel_envs.txt`.

## Seulement ce qui a changé

```sh
tazel test //... --since main
```

Parmi les cibles que nomment les étiquettes, cette commande prend celles qu'un changement peut toucher. Un changement est ce qui diffère entre
le commit que `main` et `HEAD` ont en commun et les fichiers tels qu'ils sont maintenant, commités ou non. C'est surtout utile en CI, où une
machine neuve n'a pas de cache. `tazel query //... --since main` affiche les mêmes cibles.

| Ce qui a changé | Ce qui est pris |
| --- | --- |
| un fichier qu'une cible nomme, ou auquel mène un de ses fichiers par `#include`, `@import` ou un équivalent | la cible et tout ce qui en dépend |
| `BUILD.csx`, ou un fichier qui a disparu | toutes les cibles du paquet et ce qui en dépend |
| `MODULE.csx`, `LOCK.sqlite3`, un fichier de réglages, de registres ou d'exclusions, `vendor/`, un fichier que nomme `MODULE.csx`, un sous-module | tout |
| le `BUILD.csx` d'un paquet qui a des toolchains, des plateformes ou des réglages de build | tout |
| le reste, comme un `README.md` | rien |

Rien n'est compilé pour le savoir ; dans le doute, Tazel en prend donc plus : chaque fichier qu'un nom peut désigner, chaque cible qui a un
`#include` d'une macro, et chaque paquet dont le `BUILD.csx` lit lui-même des fichiers. Tazel dit combien de cibles il a prises, et pourquoi
quand il les a toutes prises. S'il n'y en a aucune, la commande se termine avec 0. Ce qui n'est pas dans Git n'est pas vu : un fichier ignoré,
un compilateur mis à jour, une variable d'environnement.

Un clone superficiel n'atteint pas toujours le commit en commun, ce qui est une erreur. `actions/checkout` prend tout l'historique avec
`fetch-depth: 0`.

## Requêtes

`tazel query` ne lit que les fichiers de projet : motifs de cibles, `deps(x)`, `deps(x, depth)`, `rdeps(u, x)`, `rdeps(u, x, depth)`,
`kind(k, x)` (le genre est `CC.StaticLibrary`, `Zig.Test`, etc.), `tests(x)`, et `+`, `-`, `^` ou `union`, `except`, `intersect`, avec des
parenthèses. Un opérateur se tient à part, entouré d'espaces, car une étiquette peut contenir `-` et `+`. `--output label_kind` affiche le
genre avant chaque étiquette.

```text
tazel query 'deps(//app:greeter)'
tazel query 'rdeps(//..., //core:core)' --output label_kind
tazel cquery '//...' --platform linux-aarch64
tazel aquery //core:core
```

`tazel cquery` laisse de côté ce qui ne se construit pas pour la plateforme de la commande et affiche chaque cible avec sa configuration,
par exemple `//:app (linux-amd64-debug)`. Une dépendance que `Exec` ou `OnPlatform` fait passer à une autre configuration est affichée avec
celle-ci ; une cible est donc listée une fois pour chaque configuration qu'elle a dans le graphe des cibles que nomme l'expression.
`tazel aquery` affiche chaque action des cibles : ce qu'elle exécute, lit et écrit ; rien ne s'exécute.

## Couverture

`tazel coverage` construit les tests et ce qu'ils utilisent avec `-fprofile-instr-generate -fcoverage-mapping` dans
`.tazel/out/<platform>-<mode>-coverage/<fingerprint>/`, les lance avec `LLVM_PROFILE_FILE` dans leur répertoire de journal, fusionne les
profils avec llvm-profdata et écrit `coverage/coverage.lcov` dans le répertoire de la configuration avec llvm-cov, avec un résumé ;
`.tazel/out/<platform>-<mode>-coverage/current/coverage/coverage.lcov` mène au dernier. Il faut clang ; llvm-profdata et llvm-cov sont pris
à côté de clang, sinon dans le PATH. Les tests Zig s'exécutent sans couverture.

## Tazel Portal Registry

**Le Tazel Portal n'est pas encore ouvert ; il viendra après la 1.0.** D'ici là, une dépendance vient d'un registre de
[`tazel_registries.txt`](#tazel_registriestxt) ou est un `LocalModule`, et un plugin est un `LocalPlugin`. Tazel ne demande rien au
portail, et s'arrête avec une erreur qui le dit quand un module ne pourrait venir que de lui.

Une dépendance `Module.From(new() { Group, Name, Version, Alias })` vient de Tazel Portal Registry, à `https://registry.tazel.net` (ou d'un autre registre configuré dans `tazel_registries.txt`). Sa `Version` est une version ou un intervalle NuGet
([Fichiers de projet](project-files_fr-FR.md)). Le solveur Z3 est le seul : il lit le manifeste de chaque module que les demandes
atteignent, `<group>/<name>/versions/<version>/manifest.json`, et choisit le moins de modules possible, puis la plus haute version de chacun
dans l'ordre `group:module`, parmi les versions que permettent toutes les demandes et les dépendances de toutes les versions choisies ; une
version retirée ne participe que si `LOCK.sqlite3` la contient déjà. Un build utilise `LOCK.sqlite3` tel quel tant qu'il correspond à
`MODULE.csx`, sans lire de manifeste ; sinon il résout et l'écrit, avec le SHA-256 de chaque manifeste et de chaque archive. `--locked` et
`--frozen` refusent au contraire un verrou qui ne correspond pas, `tazel mod resolve` l'écrit de la même façon, et `tazel update` résout
de nouveau vers les versions les plus récentes que les demandes permettent. Chaque archive est vérifiée par le SHA-256 de son manifeste et du
verrou, et extraite une fois sous `.tazel/external` ; une archive qui n'est pas celle du verrou est une erreur, qu'elle vienne d'un registre
ou de `vendor/`. `tazel vendor` copie les versions utilisées dans `vendor/`, qui a la disposition d'un registre, et la résolution comme le
téléchargement lisent d'abord `vendor/` : un module qui l'a se construit donc hors ligne.

Les registres sont ceux de [`tazel_registries.txt`](#tazel_registriestxt) selon leur priorité (celui du module, sinon celui de l'utilisateur,
sinon le `portal-registry` intégré). Un module vient du registre de plus haute priorité qui a son index ; seul un index absent sur tous les miroirs de ce registre fait passer
Tazel au suivant. Toute autre réponse est une erreur qui nomme le registre, jamais un repli vers un registre inférieur : 401 et 403 demandent des identifiants, les
autres réponses 4xx arrêtent, et un délai dépassé ou un 5xx est retenté deux fois avec des attentes avant de passer au miroir suivant ou d'arrêter (la connexion peut prendre
10 s, une requête 30 s). `Registry =` dans `Module.From` ne demande qu'à ce registre, et deux choix différents pour un même module sont
refusés. Le verrou enregistre le nom du registre de chaque module. Le jeton d'un registre est lu d'abord dans `TAZEL_REGISTRY_<NAME>_TOKEN`,
sinon dans le trousseau du système (`tazel login [--registry <name>]` / `tazel logout [--registry <name>]`, indexé par le nom du registre
et l'ensemble canonique des miroirs afin qu'un changement d'adresse ne réutilise jamais l'ancien jeton ; sans `--registry`, le registre actif
de plus haute priorité `Priority > 0` est choisi ; les registres répertoires n'ont pas besoin de jeton ; sans trousseau en environnement
sans interface, Tazel refuse d'écrire un fichier en clair et indique `TAZEL_REGISTRY_<NAME>_TOKEN` ; quand un trousseau existe mais ne répond pas, une
réponse 404 arrête la commande, car le registre a peut-être le module pour ceux qui sont connectés), et envoyé comme jeton « bearer »
(jamais transmis après une redirection). Les identifiants sont interdits dans `tazel_registries.txt`. Les index et les manifestes venus par HTTPS sont gardés dans `$TAZEL_HOME/Cache/registries/<key>/` (clé dérivée du nom et de l'ensemble trié des miroirs), un index avec son
ETag, qui est revalidé avec `If-None-Match` à chaque résolution, et lus sans rien demander avec `--offline`.

## tazel_registries.txt

D'où viennent les modules et les plugins. Le fichier se trouve à côté de `MODULE.csx`, ou dans `$TAZEL_HOME/User/` pour tous les projets d'un utilisateur ; le
premier trouvé compte seul.

```ini
[ours]
Mirror=https://registry.example.com
Doc="Registre interne de l'entreprise"
Priority=100
Groups=com.example.*
Groups=org.example.*

[replicated]
MirrorList=registries/replicated.list
Priority=50

[trial]
Mirror="https://trial.example.com"
Priority=0        # interrogé seulement quand un module le nomme

[portal-registry] # intégré ; sans la section il est tel qu'ici
Enabled=True
Priority=1
```

- **`Mirror`** ou **`MirrorList`** est obligatoire (mutuellement exclusifs), sauf pour `portal-registry`, qui n'a ni l'un ni l'autre.
  - **`Mirror`** prend une seule adresse (non répétable) :
    - `https://`, sans requête, sans fragment et sans mot de passe.
    - `file:///home/user/registry`, ou `file:///C:/registry`, un répertoire de cette machine. Une adresse avec un hôte, comme
      `file://server/share`, est refusée, car l'ouvrir peut envoyer à ce serveur les identifiants de l'utilisateur.
    - `../registry`, `./registry`, ou `registries/local`, à partir du répertoire du fichier. Dans le fichier d'un module, c'est la meilleure forme, car un chemin
      absolu n'est juste que sur un ordinateur.
  - **`MirrorList`** nomme un fichier local (recommandé : `registries/<name>.list`, résolu depuis le répertoire de `tazel_registries.txt`) contenant une adresse de miroir par ligne dans l'ordre FIFO. `#` et `;` commencent un commentaire uniquement en début de ligne ; tout texte après une adresse est une erreur.
- **`Doc`** est une description facultative sur une ligne, affichée par `tazel registries what-is <table>`.
- **`Priority`** est un nombre de 0 à 100, obligatoire. Le registre qui a le plus grand est interrogé en premier, et deux registres actifs n'ont
  jamais le même. Un registre à 0 n'est jamais choisi de lui-même, seulement quand `Module.From` le nomme avec `Registry =` ; plusieurs
  peuvent avoir 0.
- **`Enabled`** est `True` ou `False` (sensible à la casse), et `True` quand il est omis.
- **`Groups`** nomme des groupes qui viennent de ce registre et d'aucun autre, même quand un module y manque. Personne ne peut donc mettre un
  module du même nom dans un registre interrogé plus tard. `com.example.*` est `com.example` et tout ce qui est en dessous, `com.example` ce
  groupe seul, et l'entrée la plus proche compte. Il peut être répété. Un registre désactivé garde ses groupes.
- Une valeur peut être entre guillemets simples ou doubles (`"..."` gère `\"` et `\\`, `'...'` est brut), et les espaces autour de `=` ne comptent pas. `#` commence un commentaire au début
  d'une ligne ou après une espace.

Gérez `tazel_registries.txt` et les listes de miroirs directement en ligne de commande sans perdre les commentaires ni l'ordre :

```sh
tazel registries validate [<file>] [--user]
tazel registries what-is <property|table> [--user]
tazel registries new ours --properties=Priority=50,Mirror=https://registry.example.com [--user]
tazel registries edit ours --properties=Priority=100,-Mirror,+MirrorList=registries/ours.list [--user]
tazel registries rename ours team [--user]
tazel registries delete team [--user]
tazel registries mirrorlist validate registries/ours.list
tazel registries mirrorlist new registries/ours.list --mirrors=https://eu.example.com,https://us.example.com
```

Un registre a les mêmes fichiers derrière HTTPS et dans un répertoire ; un répertoire peut donc être copié tel quel sur un serveur web. Les noms
des archives viennent du manifeste :

```text
com.example/json/index.json
com.example/json/versions/1.4.2/manifest.json
com.example/json/versions/1.4.2/com.example.json-1.4.2.tazel.tar.xz
```

Un répertoire est lu là où il est, aussi avec `--offline`, et rien n'en est gardé dans le cache. S'il est absent, ou si un fichier qu'il
contient est un lien symbolique ou ne peut pas être lu, c'est une erreur, et Tazel ne passe pas au registre suivant.

`tazel log registries` montre ce qui compte. Tazel 0.8 et antérieurs écrivaient ce fichier comme une liste numérotée ; Tazel montre un tel
fichier sous la nouvelle forme.

## Publier un module

`tazel push` met le module du répertoire courant dans un [registre](#tazel_registriestxt) qui est un répertoire. Un registre
derrière HTTPS est un tel répertoire sur un serveur web : publiez là où se trouve le répertoire, puis copiez-le.

```sh
tazel push --registry ours              # vérifier, construire, tester et publier
tazel push --registry ours --dry-run    # tout sauf l'écriture dans le registre
```

Sans `--registry`, c'est le registre dont les `Groups` contiennent le groupe du module, sinon le registre actif de plus haute
priorité `Priority` au-dessus de 0. Tazel nomme le registre et son répertoire avant de faire quoi que ce soit. Quand le registre
ne peut qu'être lu, il s'arrête et nomme ceux où l'on peut écrire, et ne passe jamais de lui-même à un autre.

`MODULE.csx` doit dire que le module peut être publié, et ce qu'il est :

```csharp
module = Module.Define(new() {
    Group = "com.example",
    Name = "json",
    Version = "1.2.0",
    Description = "Reads and writes JSON.",
    Authors = ["Jane Doe"],
    License = "MIT",                                  // ou LicenseFile = "LICENSE"
    Homepage = "https://example.com/json",            // facultatif
    GitRepository = "https://example.com/json.git"    // facultatif
});

moduleArchive = ModuleArchive.Define(new() { Push = true });
```

Ces vérifications viennent d'abord, dans cet ordre. La première qui échoue termine la commande, et rien n'est écrit.

1. **Le module :** tout ce qui manque dans `MODULE.csx` est nommé en une fois. Un module avec un `LocalModule` ne peut pas être
   publié, car personne d'autre n'a cette archive. Une version que le registre possède déjà non plus : une version publiée ne
   change jamais.
2. **Le fichier de verrouillage :** `LOCK.sqlite3` est là et correspond à `MODULE.csx`.
3. **Les fichiers :** l'archive ne contient aucun fichier compilé, et dans un dépôt Git chacun de ses fichiers est validé tel
   quel. `--allow-dirty` laisse passer les autres, et le SBOM ne nomme alors aucun commit.
4. **L'archive :** elle est dépaquetée dans un répertoire vide, où `tazel build //...` et `tazel test //...` s'exécutent en
   release. On trouve ainsi un fichier que `Exclude` écarte par erreur. `--noverify` omet cette étape, pour une CI qui vient de
   la faire.

Ensuite la version est écrite : l'archive, son SBOM CycloneDX et `manifest.json`, et en dernier sa ligne dans `index.json`. Une
publication interrompue ne montre à personne une version incomplète.

### Retirer une version

Une version publiée ne change jamais et n'est jamais supprimée, car les constructions qui l'utilisent ne marcheraient plus. Une
version défectueuse est marquée :

```sh
tazel yank com.example:json@1.4.2 --reason "Crashes on start"
tazel yank com.example:json@1.4.2 --undo
```

Tazel ne choisit plus cette version, sauf pour un module qui l'a déjà dans `LOCK.sqlite3`. Une telle construction continue. Elle
avertit en donnant la raison quand Tazel lit le registre, c'est-à-dire quand il résout ou télécharge des modules ; une construction
qui a tout ne demande rien à aucun registre et ne dit rien. `tazel update` prend une autre version, s'il y en a une qui convient. Le
registre est choisi comme pour `tazel push`.

Les fichiers restent dans le registre. Un secret qui s'est glissé dans une archive doit être remplacé là où il sert : retirer la
version ne retire pas les copies.

## Travailler sans réseau

`--offline` empêche `build`, `run`, `test`, `coverage`, `dist`, `fetch`, `modules` et `update` d'utiliser un réseau. `--frozen` est `--locked` et
`--offline` ensemble.

- **Les modules** viennent de `vendor/`, des registres qui sont un répertoire, et de ce qui est extrait dans `.tazel/external`. Les index et les
  manifestes des autres registres sont lus dans le cache.
- **Les archives de chaînes d'outils et l'image de la MicroVM** doivent déjà être là.
- **Le cache distant et l'exécuteur sont laissés de côté,** comme avec `--noremote`. `--remote-cache`, `--remote-executor` et
  `--remote-required` sont une erreur à côté.
- Ce qui manque est une erreur qui le nomme. Un build en CI qui ne doit pas changer le verrou, mais utilise un cache distant, prend `--locked`.

`tazel fetch` télécharge les modules et les plugins, et `tazel fetch --offline` dit s'ils sont là. `tazel toolchain fetch` télécharge les archives
des chaînes d'outils. Ce que fait un programme lancé par `run` ou `test` ne dépend pas de Tazel ; le bac à sable en décide.

## tazel_envs.txt

```text
# comment
<# comment #>

example-version: '0.1.0';
example-output: ("rustc" "--help");
shell-expansion: s(`$HOME`);
```

`tazel_envs.txt` se trouve à côté du `MODULE.csx` d'un module et nomme des valeurs que lisent ses fichiers `MODULE.csx` et `BUILD.csx` :

```cs
using Canonique.Tazel.Dsl.Environment;

var exampleVersion = GetEnvironment.From("example-version"); // "0.1.0"; null for a name the file does not have
```

- Il est lu avec l'analyseur lexical de `tazel_custom.txt` : les mêmes commentaires et les mêmes chaînes ; chaque valeur finit par `;`, que la
  dernière du fichier peut omettre.
- Une chaîne est la valeur telle qu'écrite. `("program" "argument")` lance un programme directement, chaque chaîne étant un argument ;
  `s("line")` donne une ligne à `/bin/sh` sous Linux, macOS et les BSD et à `cmd.exe` sous Windows. Leur valeur est ce qu'ils affichent, moins
  les fins de ligne finales. Un programme s'exécute quand sa valeur est demandée pour la première fois, une fois par commande, à la racine du
  module avec l'environnement de Tazel ; s'il échoue, il arrête le fichier de projet qui l'a demandée.
- Une valeur n'est pas une variable d'environnement : elle n'atteint ni un shell, ni un programme que Tazel lance, ni Tazel lui-même ; seul
  `GetEnvironment.From` la lit.

## Erreurs

Chaque erreur a un code, `E` et quatre chiffres, écrit `error[E0406]:`. Une erreur dans `tazel_envs.txt`, `tazel_custom.txt` ou
`tazel_options.txt` montre où elle se trouve, la ligne, une marque sous le problème, comment le corriger, où en lire plus, et une phrase légère :

```text
✖ error[E0406]: expected ';' after the value of example-version
  ╭─[ tazel_envs.txt:1:25 ]
  │
1 │ example-version: '0.1.0'
  │                         ┬
  │                         ╰── a ';' goes here
  │
  ├─ 💡 help: end every value with ';': example-version: '0.1.0';
  ├─ 📖 more: tazel explain E0406
  ╰─ 🎭 Semicolons are small, but they hold this whole file together.
```

Un terminal sans Unicode reçoit le même dessin en ASCII. Les autres erreurs disent ce qui n'a pas marché, comment le corriger quand c'est
possible, où en lire plus, et une phrase légère aussi ; un même problème reçoit toujours la même phrase.

`tazel explain E0406` affiche ce que veut dire un code avec un exemple corrigé ; `tazel explain E0406 --long` dit pourquoi et montre côte à côte
le texte faux et le texte juste. Les deux premiers chiffres disent d'où vient une erreur :

| Codes | D'où |
| --- | --- |
| `E00xx` | les fichiers texte : leurs commentaires, leurs chaînes et leurs paramètres |
| `E01xx` | la ligne de commande |
| `E02xx` | `tazel_options.txt` |
| `E03xx` | `tazel_custom.txt` |
| `E04xx` | `tazel_envs.txt` |
| `E05xx` | `MODULE.csx`, `BUILD.csx` et les builds |
| `E06xx` | les étiquettes |

Un code, une fois donné, garde son sens.
