<!-- translation-of: microvm.md sha256:03976e0314df8580aaa0461625fe357364c2efb4465c889118d1d2c6fa834b25 -->
<!-- SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com> -->
<!-- SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: CC-BY-4.0 AND CC0-1.0 -->

# La MicroVM

[English](microvm.md)

`tazel_options.txt` demande un bac à sable :

```text
sandboxing-with-microvm: true;
microvm-memory: 1024;   # MiB, or "auto" (1024)
microvm-cpus: 2;        # or "auto" (half the processors, 1 to 4)
```

`tazel custom` exécute alors ses commandes dans une MicroVM : un invité Linux sous
[Cloud Hypervisor](https://www.cloudhypervisor.org) avec KVM. L'invité voit le module (ou le répertoire de la commande quand
elle n'est dans aucun module) au même chemin, en écriture, et le `/usr` de l'hôte en lecture seule : les commandes
s'exécutent donc avec les outils de l'hôte, dont rien d'autre n'est visible. Les commandes reçoivent `PATH`, `HOME=/root`,
`TMPDIR=/tmp` et `LANG=C.UTF-8`, et rien de l'environnement de l'hôte. Une étape shell, `s("...")`, va au `/bin/sh` de
l'invité.

Un [worker d'une Ferme de Compilation](ferme_fr-FR.md#workers) exécute chaque action dans une MicroVM qui lui est propre, avec
le répertoire de l'action à `/tazel-action` à la place du module.

Les builds, les tests et les plugins de cette machine ne s'exécutent pas dans la MicroVM : demander un bac à sable les arrête
donc. `microvm-network: true` est refusé, car la MicroVM n'a pas de réseau.

## Ce qu'il lui faut

- Linux x86_64 avec KVM : `/dev/kvm`, que l'utilisateur peut lire et écrire.
- virtiofsd, qui partage les répertoires (`/usr/libexec/virtiofsd`, `/usr/lib/virtiofsd`, PATH ou `TAZEL_VIRTIOFSD`).
- Cloud Hypervisor v55.0 : téléchargé une fois dans `~/.cache/tazel/cloud-hypervisor` et vérifié par son SHA-256, ou
  `TAZEL_CLOUD_HYPERVISOR`.
- L'image de l'invité, dans un répertoire nommé par `TAZEL_MICROVM_IMAGE`. Les versions publiées de Tazel ne contiennent pas
  encore l'image : construisez-la donc ([plus bas](#construire-limage)) ; sans la variable, Tazel la cherche dans sa propre
  version publiée et s'arrête. Chaque fichier est comparé aux `SHA256SUMS` de l'image avant le démarrage.

## Fonctionnement

```text
tazel ──vsock (socket Unix de Cloud Hypervisor, CONNECT 1024)──▶ tazel-guest (PID 1 dans l'invité)
  │                                                                │
  ├─ cloud-hypervisor  (un processus à part)                       ├─ monte /proc, /sys, /dev, /tmp, /run
  ├─ virtiofsd × 3     (le module, /usr en lecture seule, /etc)    ├─ monte les partages (virtio-fs)
  └─ attend Ready, envoie Run, affiche Output, renvoie Exit        └─ exécute chaque commande, transmet sa sortie
```

- Le noyau de l'invité est un Linux à support long de kernel.org, sur la base de `tinyconfig` avec `microvm/kernel.config` :
  virtio (PCI, console, vsock, système de fichiers), démarrage PVH, sans modules ni périphérique réseau.
- L'initramfs contient `tazel-guest` (`src/Canonique.Tazel.Guest`), publié de façon autonome pour linux-musl et élagué, à
  côté du chargeur de musl, et les bibliothèques d'Alpine dont il a besoin (musl, libgcc, libstdc++). Le noyau démarre le
  chargeur comme premier processus ; le `/lib` de l'invité peut donc être le `/usr/lib` de l'hôte.
- L'agent atteint la bibliothèque C par `[LibraryImport]` ; il refuse un répertoire de travail hors de ce qui est partagé en
  écriture.
- Les messages sont un octet de type, une longueur petit-boutiste et un contenu (`src/Shared/MicroVMProtocol.cs`, le même
  fichier des deux côtés).
- Cloud Hypervisor et virtiofsd sont des processus à part : quand l'un d'eux meurt, la commande échoue avec E0504 et la fin de
  la console de l'invité, et Tazel continue. À la fin, Tazel demande à l'invité de s'éteindre, puis arrête ce qui reste et
  supprime son répertoire d'exécution.

## Construire l'image

```text
dotnet run microvm/build.cs -- <work directory> <output directory>
TAZEL_MICROVM_IMAGE=<output directory> tazel custom <command>
```

Il faut make, un compilateur C, flex, bison et bc pour le noyau. Chaque téléchargement (le noyau et les trois paquets
d'Alpine) est comparé au SHA-256 écrit dans `microvm/build.cs`, et les mêmes entrées donnent les mêmes octets.

Le noyau est sous licence GPL-2.0, musl sous MIT, et libgcc et libstdc++ sous GPL-3.0 avec la GCC Runtime Library Exception ;
une version publiée de l'image est accompagnée du code source exact du noyau dont elle est issue.
