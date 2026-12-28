<!-- translation-of: packaging.md sha256:9cb8669f140d28b49ddfb8ea84f2f7519cb5497f99d8d3dd25b731ee68c8a672 -->
<!-- SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com> -->
<!-- SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: CC-BY-4.0 AND CC0-1.0 -->

# Canonique.Tazel.Packaging

[English](packaging.md)

Le paquet NuGet Canonique.Tazel.Packaging lit et écrit les paquets de Tazel, comme NuGet.Packaging le fait pour NuGet. Tazel
lui-même et le SDK des plugins l'utilisent ; un outil qui crée, vérifie ou sert des modules et des plugins de Tazel peut
l'utiliser aussi. Sa seule dépendance est Lzma.Net.

| Type | Ce qu'il fait |
| --- | --- |
| `TazelPackageIdentity` | un groupe, un nom et une version SemVer 2.0.0, vérifiés ; `BaseName` est `$group.$name-$version`, `FileName` y ajoute `.tazel.tar.xz` |
| `TazelPackageArchive` | `Write` crée un `.tazel.tar.xz` dont les octets sont les mêmes pour les mêmes fichiers ; `Unpack` refuse les liens, les périphériques, les chemins absolus, `..`, les entrées hors de l'unique répertoire racine, et plus de 100 000 entrées ou 1 Gio |
| `Sha256Sums` | le SHA-256 d'un fichier, sa ligne dans un fichier `.sha256sums`, et la somme qu'un tel fichier donne pour un nom |
| `TazelPluginManifest` | `tazel-plugin.json` : lu et vérifié, ou écrit avec ses clés triées |
| `Spdx.SpdxExpressionParser` | des expressions de licence SPDX vers un arbre de `SpdxLicense`, `SpdxLicenseReference`, `SpdxWith`, `SpdxAnd` et `SpdxOr` |
| `Spdx.SpdxLicenseList` | la liste des licences SPDX 3.29.0 et la vérification d'une expression par rapport à elle |

Un problème dans un paquet est une `TazelPackageException`, et une expression mal formée une `SpdxExpressionException` dont
`Reason` dit ce qui ne va pas et `Position` où.

## Expressions SPDX

```csharp
using Canonique.Tazel.Packaging.Spdx;

var expression = SpdxExpressionParser.Parse("MIT OR GPL-2.0-only WITH Classpath-exception-2.0");
foreach (var problem in SpdxLicenseList.Current.Check(expression))
{
    Console.WriteLine($"{problem.Kind} {problem.Id}: {string.Join(", ", problem.Suggestions)}");
}
```

AND lie plus fortement que OR, et WITH plus que les deux ; `ToString` écrit les parenthèses dont l'arbre a besoin et aucune
autre, si bien qu'une expression écrite se relit en un même arbre. Les identifiants et les opérateurs sont lus sans égard à
la casse. L'analyseur ne fait jamais déborder la pile : les parenthèses s'imbriquent sur 64 niveaux au plus, et une
expression nomme au plus 1000 licences. `Check` signale les licences et les exceptions absentes de la liste, avec jusqu'à
trois noms proches, et celles qui sont obsolètes, avec ce qui les remplace (`GPL-2.0-only` et `GPL-2.0-or-later` pour
`GPL-2.0`, seulement `GPL-2.0-or-later` pour `GPL-2.0+`).

La liste est constituée de `spdx/licenses.json` et `spdx/exceptions.json` du dépôt, non modifiés ;
`dotnet run spdx/update.cs -- <version>` les remplace par ceux d'une autre version de spdx/license-list-data.
