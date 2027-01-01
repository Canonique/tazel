<!-- translation-of: ferme.md sha256:56d36fbe7aa4b93e544e5219b2d0090ee474b35b4e0e65dd7d97c8dd774204b2 -->
<!-- SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: CC-BY-4.0 AND 0BSD -->

# Ferme de Compilation

[English](ferme.md)

La Ferme de Compilation est le serveur de Tazel pour le cache et l'exécution à distance. Elle conserve les résultats des actions
pour d'autres machines et, avec des [workers](#workers), elle fait exécuter des actions. Elle parle la Remote Execution API v2,
avec Tazel et avec d'autres clients de cette API.

```text
tazel ferme token create ci --scopes cache-read,cache-write   # prints the token, once
tazel ferme serve --listen grpcs://0.0.0.0:8980 --certificate ferme.pem --certificate-key ferme.key
```

Un module l'utilise comme n'importe quel cache REAPI ([Cache distant](remote-cache_fr-FR.md)) :

```cs
cache = Cache.Define(new() {
    Remote = Remote.From("grpcs://cache.example.com:8980", new() {
        Write = Environment.GetEnvironmentVariable("CI") == "true",
        Token = Environment.GetEnvironmentVariable("TAZEL_CACHE_TOKEN")
    })
});
```

Le serveur est un programme à part, `tazel-ferme`, livré avec Tazel et lancé par `tazel ferme`. Il a besoin du runtime
ASP.NET Core 10 ; le reste de Tazel n'en a pas besoin. Il s'arrête avec Ctrl+C, ou quand le `tazel` qui l'a lancé se termine.

## Réglages

Les réglages unifiés se trouvent dans `$TAZEL_HOME/User/ferme_settings.txt` (syntaxe INI, remplaçant les anciens `ferme_options.txt` et `ferme_worker_options.txt`). Aucun autre fichier ne le remplace : un second Ferme sur une machine a son propre `TAZEL_HOME`. Ils se gèrent avec `tazel ferme settings validate|what-is|get|edit|delete` :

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

Les anciens fichiers `ferme_options.txt` et `ferme_worker_options.txt` restent lisibles jusqu'à Tazel 1.0.0. Chaque réglage est aussi une option de la ligne de commande, qui l'emporte :

```text
# The Ferme de Compilation of this machine.
listen: "grpcs://0.0.0.0:8980";
certificate: "ferme.pem";        # relative to the file it stands in
certificate-key: "ferme.key";

directory: "/srv/ferme";
max-size: 200G;

anonymous: cache-read;
```

| Réglage | Signification | Défaut |
| --- | --- | --- |
| `listen` | où elle écoute : `grpcs://<IP>:<port>`, `grpc+unix:///<path>` ou `grpc://<IP>:<port>` ; `0.0.0.0` et `[::]` sont toutes les adresses | aucun ; il faut le donner |
| `certificate`, `certificate-key` | des fichiers PEM, pour `grpcs://` ; le premier contient aussi les certificats entre lui et la racine | aucun |
| `directory` | où sont les blobs, les résultats et les jetons | `$TAZEL_HOME/Ferme` |
| `max-size` | le plus qu'elle contient, par exemple `500M`, `20G` ou `1T` | `10G` |
| `max-blob-size` | le plus grand fichier qu'elle accepte | `4G`, ou `max-size` s'il est plus petit |
| `anonymous` | ce que peut faire un client sans jeton : `none`, `cache-read` ou `"cache-read,cache-write"` | `none` |
| `instance` | le nom d'instance que les clients doivent donner (`Instance` dans `MODULE.csx`) | aucun |
| `execution` | `true` fait exécuter des actions par des [workers](#workers) | `false` |

- Une valeur qui contient d'autres signes que des lettres, des chiffres, `-` et `_` se met entre guillemets.
- Un `ferme_options.txt` dans le répertoire d'un projet n'est pas lu : un projet ne décide pas de ce que sert une machine.
- Un nouveau certificat est lu quand le serveur redémarre.

## Qui peut faire quoi

- **Les jetons** ont les portées `cache-read`, `cache-write`, `execute` et `worker`. Les deux dernières servent à
  l'[exécution](#workers). Un jeton qui n'a que `cache-write` peut stocker et demander ce qui manque, mais ne lit aucun fichier
  ni aucun résultat. `tazel ferme token create <name>` en affiche un nouveau ; la Ferme n'en garde que le SHA-256.
  `tazel ferme token list` montre les noms, les portées et les dates, et `tazel ferme token revoke <name>` en révoque un
  aussitôt, pendant que le serveur tourne. Un worker connecté avec ce jeton ne reçoit plus de bail, et ses résultats ne sont plus
  acceptés. Ces commandes prennent `--directory`, comme `serve`.
- **`grpcs://`** est du TLS. Utilisez-le partout où d'autres partagent le réseau.
- **`grpc+unix://`** est un socket que seul votre propre utilisateur peut ouvrir.
- **`grpc://`** n'a pas de TLS ; les clients n'y envoient donc pas de jeton, et `anonymous` doit dire ce que chacun sur ce
  réseau peut faire. Qui peut écrire décide de ce que les autres lient : ne laissez tout le monde écrire que là où vous faites
  confiance à tout le monde, ou signez les résultats ([Résultats signés](remote-cache_fr-FR.md#résultats-signés)).

## Compression

Tazel envoie et reçoit compressés avec zstd (`compressed-blobs/zstd/` de la Remote Execution API) les blobs trop grands pour un
lot, sauf avec `--noremote-cache-compression`, et d'autres clients peuvent le faire aussi. Les lots voyagent tels quels, et la
Ferme garde chaque blob tel quel ; `max-size` compte donc des octets non compressés.

- Un blob est compressé de nouveau à chaque lecture, au niveau 1 de zstd, ce qui prend environ 2 Mio de mémoire par lecture. 128
  lectures de ce genre se font à la fois, et les autres attendent leur tour. Une lecture dont le client ne prend rien pendant
  une minute se termine.
- Un envoi est décompressé à mesure qu'il arrive. Il prend une fenêtre de 8 Mio ou, pour un blob plus grand, sa taille arrondie
  à la puissance de deux supérieure, 128 Mio au plus, et tous les envois ensemble prennent 512 Mio au plus. Les autres attendent
  leur tour, chacun retenant au plus les 6 Mio que son client a envoyés d'avance. Ils peuvent demander ensemble 2 Gio de
  fenêtres, soit 256 envois de petits blobs et environ 1,5 Gio retenus ; un de plus est refusé avec `RESOURCE_EXHAUSTED`, comme
  l'est celui qui a attendu 5 minutes.
- Un envoi, compressé ou non, se termine quand rien n'arrive pendant une minute, ou quand moins de 16 Kio par seconde arrivent
  sur une plus longue durée.
- Une lecture compressée ne prend pas de `read_limit`. Un envoi interrompu recommence du début, compressé ou non.

## Ce qu'elle conserve

- Un fichier ne porte son nom, son SHA-256, qu'une fois arrivé en entier et vérifié. Un envoi incorrect ou interrompu ne laisse
  rien.
- Un résultat n'est donné que tant que tous les fichiers qu'il nomme sont là, et ses fichiers ne partent pas avant lui.
- Quand `max-size` est atteint, ce qui n'a pas servi depuis le plus longtemps part en premier. Chaque fichier et chaque résultat
  compte 4 Kio en plus de ses octets.
- Un fichier est vérifié par son SHA-256 quand il est lu en entier. S'il a été abîmé sur le disque, il est supprimé, pour qu'un
  client l'envoie de nouveau.
- Un seul serveur utilise un répertoire à la fois.
- Le serveur n'écrit aucune adresse de client dans son journal.

## Workers

Avec `execution: true`, les clients dont le jeton a la portée `execute` peuvent faire exécuter des actions. Un worker est une
autre machine, ou la même, qui les exécute :

```text
tazel ferme token create builder1 --scopes worker      # at the Ferme; put the token in a file on the worker
tazel ferme worker --server grpcs://ferme.example.com:8980 --token-file /etc/tazel/worker-token
```

Un worker a besoin de Linux x86_64 et de [ce qu'il faut à la MicroVM](microvm_fr-FR.md#ce-quil-lui-faut) : KVM, virtiofsd et
l'image de l'invité. C'est lui qui se connecte à la Ferme ; il n'a donc besoin d'aucun port ouvert.

Tazel envoie une action à une Ferme, ou à un autre exécuteur de `Execution.Remote`, quand son programme est l'une de ses entrées
ou vient d'une [archive de chaîne d'outils](project-files_fr-FR.md#chaînes-doutils). Les actions qui lancent un compilateur de
cette machine, ou nomment un autre de ses chemins, restent ici ; `--remote-required` dit lesquelles. Les autres clients de l'API
décident pour eux-mêmes.

Une archive de chaîne d'outils accompagne les actions qui l'utilisent :

- Ses fichiers sont des entrées sous `.tazel-toolchains/<sha256>/`, et la commande les y nomme. Elle est envoyée une fois ;
  ensuite, une commande demande seulement si le serveur l'a encore.
- Ce que l'archive n'apporte pas, comme les en-têtes et les bibliothèques de la bibliothèque C, vient du `/usr` du worker.
  Donnez à la chaîne d'outils un `Sysroot` dans une archive pour avoir les mêmes partout. Une compilation qui a lu des en-têtes
  du worker est gardée par la Ferme qui l'a exécutée, et n'est pas donnée au cache distant du module.
- Un worker installe l'archive une fois et la donne à chaque action en lecture seule ; seule la première action l'attend donc.
  Une action qui écrit dans sa chaîne d'outils échoue.
- Les archives installées prennent au plus la moitié du `max-size` du worker, avec 4 Kio pour chacun de leurs fichiers ; celles
  qui n'ont pas servi depuis le plus longtemps partent en premier. Une archive plus grande est copiée pour chaque action, ce qui
  prend plus de temps qu'une petite compilation. Donnez donc au worker un `max-size` de plus du double de la taille extraite de
  l'archive, et prenez une archive sans les parties dont un build n'a pas besoin.
- Un worker qui démarre les installe de nouveau, à partir des fichiers qu'il a gardés.

- **Chaque action a une MicroVM qui lui est propre**, démarrée pour elle et disparue après elle. La commande n'a pas de réseau.
  De la machine, elle voit `/usr`, en lecture seule, et son propre répertoire, à `/tazel-action` sur chaque worker. Les
  compilateurs d'une action sont donc ceux du worker, sauf s'ils sont parmi ses entrées : donnez les mêmes à tous les workers,
  ou distinguez-les avec `properties`.
- **Ses entrées sont des copies**, vérifiées chaque fois par leur SHA-256. Quoi qu'une commande leur fasse, l'action suivante les
  reçoit telles qu'elles étaient. Les archives de chaînes d'outils sont l'exception : leurs fichiers sont vérifiés à
  l'installation, et la MicroVM ne peut que les lire.
- **Ses sorties sont lues quand plus rien ne s'exécute**, et aucun lien n'est suivi. Un lien qui sort du répertoire de l'action,
  un périphérique ou un tube à la place d'une sortie fait échouer l'action.
- **Elle a des limites** : la mémoire et les processeurs ci-dessous, 64 Gio d'entrées et autant de sorties, 64 Mio affichés sur
  chacune des sorties standard et d'erreur, et son délai. Les entrées gardées partent quand il reste moins de `min-free` sur le
  disque ; si cela ne suffit pas, les actions s'arrêtent, et la Ferme essaie un autre worker.

Un worker à qui SIGTERM demande de s'arrêter, comme le fait `systemctl stop`, ne prend plus rien et a une minute pour finir.
Après Ctrl+C, ou quand un worker ou sa connexion tombe, la Ferme donne ses actions à d'autres.

Ses réglages se trouvent dans `$TAZEL_HOME/User/ferme_worker_options.txt`, écrit comme celui du serveur :

| Réglage | Signification | Défaut |
| --- | --- | --- |
| `server` | la Ferme : `grpcs://<host>:<port>` ou `grpc+unix:///<path>` | aucun ; il faut le donner |
| `token-file` | le fichier du jeton ; pas un fichier que tout le monde sur la machine peut lire (un groupe le peut, pour un service à part) | aucun ; il faut le donner |
| `instance` | le nom d'instance de la Ferme | aucun |
| `name` | le nom du worker ; il figure dans les résultats qu'il produit | le nom de la machine |
| `slots` | combien d'actions s'exécutent à la fois | autant qu'il en tient, en laissant un quart de la mémoire |
| `microvm-memory`, `microvm-cpus` | ce que reçoit chaque action, en Mio et en processeurs | `2048`, `1` |
| `properties` | ce qu'il offre en plus de `OSFamily=linux` et `ISA=x86-64`, par exemple `"gcc=16,pool=large"` | aucun |
| `directory` | où les entrées sont gardées et les actions exécutées | `$TAZEL_HOME/FermeWorker` |
| `max-size` | combien d'entrées il garde entre les actions, chaînes d'outils installées comprises | `10G` |
| `min-free` | la place que les actions laissent sur le disque | `1G` |

Qui a la portée `execute` peut utiliser les processeurs des workers pour n'importe quoi, et qui a la portée `worker` décide de ce
que sont les résultats. Ne donnez la seconde qu'à des machines que vous administrez vous-même.
