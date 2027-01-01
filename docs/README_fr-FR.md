<!-- translation-of: README.md sha256:d451c80f9cbb609a8fab28b70fcd853029acde683fe6cd53fa5762fd1ad8f9e0 -->
<!-- SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com> -->
<!-- SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: CC-BY-4.0 AND 0BSD -->

# Documentation de Tazel

[English](README.md)

| Document | Contenu |
| --- | --- |
| [Fichiers de projet](project-files_fr-FR.md) | `MODULE.csx`, `BUILD.csx` et les chaînes d'outils, avec tous les réglages |
| [Plugins](plugins_fr-FR.md) | créer, empaqueter et charger des plugins, et leurs étapes de build |
| [Empaquetage](packaging_fr-FR.md) | Canonique.Tazel.Packaging : lire et écrire des paquets, expressions de licence SPDX |
| [Cache distant](remote-cache_fr-FR.md) | partager les résultats des actions entre machines par un cache qui parle le protocole HTTP de Bazel |
| [Ferme de Compilation](ferme_fr-FR.md) | `tazel ferme` : le serveur de cache distant de Tazel, ses réglages et ses jetons |
| [MicroVM](microvm_fr-FR.md) | le bac à sable : ce dans quoi s'exécute tazel custom, ce qu'il lui faut, et la construction de son image |
| [Commandes](commands_fr-FR.md) | les commandes de `tazel`, leurs options, et `tazel_options.txt`, `tazel_custom.txt` et `tazel_envs.txt` |
| [Messages pour les programmes](messages_fr-FR.md) | ce qu'affichent `--message-format=jsonl` et `xml`, pour les IDE et les systèmes de CI |
| [Architecture](architecture_fr-FR.md) | les projets de la solution et le déroulement d'un build |
| [Développement](development_fr-FR.md) | construire, tester, fuzzer et mesurer Tazel, et sa CI |
| [Référence](reference/index_fr-FR.md) | les types C# des fichiers de projet, produite avec DocFX |

Le [README](../README.fr.md) dit ce qu'est Tazel.
