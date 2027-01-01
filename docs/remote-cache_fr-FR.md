<!-- translation-of: remote-cache.md sha256:1b362f5634a159efbe46119f606ccdb7a0b41e031f3c7639d1820526ff11ae53 -->
<!-- SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com> -->
<!-- SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: CC-BY-4.0 AND 0BSD -->

# Cache distant

[English](remote-cache.md)

Un cache distant conserve les sorties des actions, pour qu'une autre machine, ou une autre copie de travail sur la même, les
prenne au lieu de relancer le compilateur. Tazel parle le protocole de cache HTTP de Bazel ; un cache comme
[bazel-remote](https://github.com/buchgr/bazel-remote) peut donc le servir.

```cs
using System;

cache = Cache.Define(new() {
    Remote = Remote.From("https://cache.example.com", new() {
        Read = true,                                              // default: true
        Write = Environment.GetEnvironmentVariable("CI") == "true", // default: false
        Token = Environment.GetEnvironmentVariable("TAZEL_CACHE_TOKEN")
    })
});
```

- L'URL est en `https` ; `http` seulement pour un cache sur cette machine (`localhost`, `127.0.0.1`, `[::1]`).
- `Token` va dans l'en-tête `Authorization`. Un jeton qui commence par le mot `Basic` ou `Bearer` et une espace est envoyé
  tel quel : un cache derrière une authentification HTTP basique prend donc `Basic`, une espace, et le base64 de
  `user:password` ; tout autre jeton est envoyé après `Bearer` et une espace.
- `Read` prend des résultats dans le cache avant qu'une action s'exécute ; `Write` lui donne les résultats des actions
  exécutées ici. Une machine qui ne fait que lire, comme un build de pull request, n'écrit jamais.

Tazel a un serveur de cache à lui, la [Ferme de Compilation](ferme_fr-FR.md), pour une adresse `grpcs://`.

## S3 et Redis

Tazel conserve aussi lui-même un cache distant dans un bucket S3 ou sur un serveur Redis, sans intermédiaire. Les résultats
sont signés et scellés exactement comme par HTTP, et chaque contenu lu est vérifié par son SHA-256.

```cs
Remote = Remote.From("s3://build-cache/team-a", new() {          // bucket, then an optional prefix
    Region = "eu-central-1",                                     // default: the AWS chain's
    Endpoint = "https://minio.example.com",                      // only for an S3-compatible store
    Write = true, SigningKey = "...", PublicKey = "..."
})

Remote = Remote.From("rediss://cache.example.com:6380", new() {
    Token = Environment.GetEnvironmentVariable("REDIS_PASSWORD"), // the password; rediss:// only
    TimeToLive = TimeSpan.FromDays(7),                           // default: as long as Redis keeps it
    MaxBlobSize = 8L.Mebibytes()                                 // default: 4 MiB
})
```

- **S3 :** les objets `<prefix>/ac/<key>` et `<prefix>/cas/<sha256>`, comme dans le cache HTTP. Les identifiants viennent de
  la chaîne AWS standard (variables d'environnement, profil, rôle de l'instance), jamais de MODULE.csx, qui n'accepte pas de
  `Token` pour `s3://`. `Endpoint` nomme un stockage compatible S3 comme MinIO, Cloudflare R2 ou le point d'accès
  d'interopérabilité de Google Cloud Storage, en `https://` (`http://` seulement sur cette machine) ; le bucket est alors
  placé dans le chemin.
- **Redis :** les clés `ac:<key>` et `cas:<sha256>`. `rediss://` parle TLS et prend `Token` comme mot de passe ; `redis://`
  n'a pas de TLS, ne prend pas de `Token`, et le build avertit que sa place est sur un réseau de confiance. Redis garde tout
  en mémoire ; un blob plus grand que `MaxBlobSize` n'est donc pas stocké, et le build le dit une fois.
- `--remote-cache` accepte aussi `s3://`, `redis://` et `rediss://`.

## Ce qui est partagé

La clé d'une action est le SHA-256 de ce qui décide de ses sorties sur n'importe quelle machine : la plateforme où Tazel
s'exécute, la ligne de commande, la version des programmes qui les font (compilateur, archiveur et éditeur de liens, par leur
fichier et `--version`), son environnement sans `HOME`, `TMPDIR`, `TMP` ni `TEMP`, et
le chemin et l'empreinte de chaque entrée déclarée. Le répertoire où se trouve le module n'en fait pas partie : les commandes
de Tazel nomment les fichiers par rapport au module, et deux copies de travail partagent donc leurs résultats.

Sous cette clé, le cache conserve un `ActionResult` de la Remote Execution API, à `/ac/<key>`, avec chaque sortie et le
fichier de dépendances à `/cas/<sha256>`. Les en-têtes qu'un compilateur trouve de lui-même ne sont connus qu'après son
exécution ; Tazel les stocke, chacun avec son empreinte, comme un fichier de plus du résultat. Un résultat n'est pris que si
chacun de ces en-têtes a ici l'empreinte qu'il avait là où le résultat a été produit ; un en-tête différent fait donc
exécuter l'action.

Chaque fichier est vérifié par son SHA-256 et sa taille avant d'être mis en place, et un résultat qui écrirait hors du module
est refusé. Les étapes des plugins s'exécutent dans `tazel-plugin-host` et ne sont jamais prises dans le cache.

## Quand le cache est absent

Un cache injoignable, ou qui répond par une erreur, est signalé une fois par un avertissement, et le build continue sans lui.
Un build n'échoue jamais à cause de son cache distant.

## Résultats signés

Sans clés, quiconque peut écrire dans le cache décide de ce que prennent les lecteurs. Avec des clés, les lecteurs ne prennent
que ce qu'a écrit le détenteur de la clé de signature :

```text
tazel cache keygen                      # ed25519+ml-dsa-65: both must verify
tazel cache keygen --algorithm=ml-dsa   # ML-DSA-65 alone, FIPS 204
tazel cache keygen --algorithm=ed25519  # Ed25519 alone
```

```cs
using System;

cache = Cache.Define(new() {
    Remote = Remote.From("https://cache.example.com", new() {
        Write = Environment.GetEnvironmentVariable("CI") == "true",
        Token = Environment.GetEnvironmentVariable("TAZEL_CACHE_TOKEN"),
        PublicKey = "ed25519+ml-dsa-65:…",                                // every reader
        SigningKey = Environment.GetEnvironmentVariable("TAZEL_CACHE_SIGNING_KEY")   // the writers only
    })
});
```

- Une clé dit son algorithme : `ed25519:`, `ml-dsa-65:` ou `ed25519+ml-dsa-65:`, puis la clé en base64. Rien d'autre ne le
  choisit. Une clé que Tazel ne peut pas lire arrête le build avec `error[E0505]`.
- `ed25519+ml-dsa-65`, le choix par défaut de `tazel cache keygen`, signe avec les deux algorithmes. Un résultat n'est pris
  que si les deux signatures sont valides ; il reste donc sûr tant que l'un des deux algorithmes tient :
  - Ed25519 si ML-DSA-65 était cassé ;
  - ML-DSA-65 contre une attaque sur les courbes elliptiques ou un ordinateur quantique.

  Les deux moitiés signent le message précédé d'une étiquette fixe ; aucune des deux n'est donc à elle seule une signature du
  message.
- Les clés `rsa-4096:` (Tazel 0.2.0 à 0.5.0) ne sont plus acceptées ; créez une nouvelle paire.
- Avec une `SigningKey`, chaque résultat écrit reçoit un fichier de plus, sa fiche de signature : l'algorithme et la signature
  de la clé de l'action et des autres fichiers du résultat. Ed25519 et ML-DSA-65 viennent de BouncyCastle, le même sur chaque
  hôte.
- Avec une `PublicKey`, un résultat n'est pris que si sa fiche nomme l'algorithme de cette clé et si la clé valide sa
  signature. Un résultat non signé, signé par une autre clé ou avec un autre algorithme n'est pas pris ; c'est signalé une fois
  par un avertissement, et les actions s'exécutent ici.
- `PublicKey` accepte plusieurs clés pendant qu'une nouvelle remplace l'ancienne. Donnez les deux à chaque lecteur, puis signez
  avec la nouvelle, et retirez l'ancienne quand ses résultats ne servent plus :

  ```cs
  PublicKey = ["ed25519+ml-dsa-65:<new>", "ed25519+ml-dsa-65:<old>"],
  ```

- Écrire avec une `PublicKey` et sans `SigningKey` donne un avertissement : aucun lecteur qui fait confiance à la clé ne prend
  ce qu'écrit un tel build.

La clé publique a sa place dans `MODULE.csx`. Gardez la clé de signature comme un secret des machines qui écrivent, par exemple
la CI de la branche par défaut.

## Résultats scellés

La signature dit qui a écrit un résultat ; elle ne le cache pas. Avec des clés de scellement, le cache, et quiconque se trouve
entre lui et vous, ne voit que du texte chiffré :

```text
tazel cache keygen --algorithm=ml-kem-768   # prints an EncryptionKey and a DecryptionKey
```

```cs
Remote = Remote.From("https://cache.example.com", new() {
    Write = Environment.GetEnvironmentVariable("CI") == "true",
    EncryptionKey = "ml-kem-768:…",                                              // the writers
    DecryptionKey = Environment.GetEnvironmentVariable("TAZEL_CACHE_DECRYPTION_KEY") // the readers only
})
```

- Une machine qui écrit avec une `EncryptionKey` donne à chaque résultat un secret qui lui est propre :
  - elle encapsule pour la clé un nouveau secret ML-KEM-768 (FIPS 203) ;
  - elle dérive de ce secret une clé AES-256 avec HKDF-SHA-256, liée à la clé de l'action ;
  - elle scelle chaque fichier du résultat avec AES-256-GCM, par blocs de 64 Kio ;
  - elle stocke l'encapsulation comme un fichier de plus du résultat.
- Un bloc est lié à son fichier, à sa place dans le fichier et à la fin du fichier. Un fichier scellé ne peut donc être ni
  modifié, ni tronqué, ni réordonné, ni présenté comme un autre fichier du résultat.
- Un lecteur qui a une `DecryptionKey` ne prend que les résultats scellés pour elle ; un lecteur qui n'en a pas ne prend aucun
  résultat scellé. Dans les deux cas, un résultat qu'il ne peut pas ouvrir est signalé une fois par un avertissement, et les
  actions s'exécutent ici. `DecryptionKey` accepte plusieurs clés comme `PublicKey` ; un résultat dit pour quelle paire il a été
  scellé.
- Le cache voit toujours les chemins des fichiers et leurs tailles exactes. Il ne voit ni leur contenu, ni les entrées que le
  compilateur a trouvées de lui-même.
- La signature et le scellement vont ensemble. Une signature couvre l'encapsulation et les fichiers scellés ; un lecteur qui
  fait confiance à la `PublicKey` sait donc qui a scellé ce qu'il ouvre.
- Les fichiers scellés sont nouveaux à chaque fois ; le cache garde donc une copie par résultat et ne partage pas les fichiers
  identiques entre les résultats.
- `tazel cache validate --remote` vérifie que la DecryptionKey ouvre ce que l'EncryptionKey scelle.
- Le scellement ne dépend pas du transport. Un cache lu sans TLS ne montre toujours que du texte chiffré, avec les chemins, les
  tailles et les clés des actions en clair ; pour que ceux-ci restent privés aussi, lisez par TLS ou SSH.

L'EncryptionKey peut être publique ; la DecryptionKey est le secret de chaque machine qui lit.
