<!-- translation-of: plugins.md sha256:098752097348c53a43385069007d1e41b6faee1f99d87a9e61f00bdf0a72458b -->
<!-- SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com> -->
<!-- SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: CC-BY-4.0 AND CC0-1.0 -->

# Plugins

[English](plugins.md)

Un plugin ajoute à ce que les fichiers `BUILD.csx` peuvent déclarer. C'est une bibliothèque de classes .NET 10, créée avec le
SDK de projet `Canonique.Tazel.PluginSdk` et empaquetée par `dotnet pack` en `$group.$name-$version.tazel.tar.xz`.

## Créer un plugin

```text
dotnet new install Canonique.Tazel.PluginTemplates
dotnet new tazel-plugin -n Greeter --group com.example.tools --pluginName greeter
cd Greeter
dotnet pack -c Release -o out
```

```xml
<Project Sdk="Canonique.Tazel.PluginSdk/0.8.6">
  <PropertyGroup>
    <TazelPluginGroup>com.example.tools</TazelPluginGroup>
    <TazelPluginName>greeter</TazelPluginName>
    <Version>0.1.0</Version>
  </PropertyGroup>
</Project>
```

Le SDK :

- cible `net10.0`, le runtime de Tazel ;
- référence `Canonique.Tazel.PluginApi` de sa propre version avec `ExcludeAssets="runtime"` et `PrivateAssets="all"` : le
  plugin se compile avec elle, ne la livre jamais et ne la transmet pas ;
- arrête le build quand le groupe, le nom ou la version SemVer manque ou est incorrect ;
- écrit le groupe, le nom et la version dans l'assembly, comme `TazelPluginAttribute` ;
- fait écrire à `dotnet pack` l'archive et son `.sha256sums` au lieu d'un `.nupkg`. L'archive contient les assemblies du
  plugin, celles de ses `ProjectReference` et `PackageReference`, et `tazel-plugin.json` ; l'API des plugins et le DSL en sont
  exclus, quel que soit ce qui les a amenés.

## Le plugin

```cs
using Canonique.Tazel.PluginApi;
using Canonique.Tazel.PluginApi.Steps;

namespace Greeter;

public sealed class Plugin : ITazelPlugin
{
    public void Apply(IPluginContext context) => context.Import("Greeter");
}

public static class Greetings
{
    public static Canonique.Tazel.Dsl.Common.Target File(string name, string text) =>
        Step.Declare(name, new()
        {
            Outputs = ["greeting.txt"],
            Key = text,
            Run = async (step, cancel) =>
                await System.IO.File.WriteAllTextAsync(Path.Combine(step.OutputDirectory, "greeting.txt"), text, cancel),
        });
}
```

- L'assembly d'entrée a une classe publique qui implémente `ITazelPlugin`, avec un constructeur public sans paramètres. Tazel
  la crée et appelle `Apply` avant l'exécution des fichiers `BUILD.csx` du module.
- `IPluginContext.Import` permet à chaque `BUILD.csx` du module d'utiliser un espace de noms sans `using` ; `Status` affiche
  une ligne.
- Les types publics des assemblies du plugin sont là pour que les fichiers `BUILD.csx` les appellent.

## Étapes

`Step.Declare(name, new() { ... })` déclare une étape de build ; un `BUILD.csx` peut aussi l'appeler directement, avec
`using Canonique.Tazel.PluginApi.Steps;`.

| Réglage | Ce que c'est |
| --- | --- |
| `Inputs` | les fichiers sous le fichier de projet que l'étape lit |
| `Outputs` | les fichiers que l'étape écrit, relatifs à son répertoire de sortie |
| `Key` | un texte qui change ce que l'étape produit, comme ses options |
| `Run` | le travail : `(IStepContext step, CancellationToken cancel) => Task` |
| `Depends`, `Visibility`, `TargetConstraints`, `Tags` | comme pour toute cible |

Une étape n'est relancée que si sa clé, une entrée, une sortie ou ce dont elle dépend a changé. Une étape peut dépendre d'un
exécutable que le build produit ; `step.Dependencies["//:gen"]` est son chemin, et `step.RunAsync` lance un programme
directement avec l'environnement des actions. Une cible de la famille C ou Zig qui dépend d'une étape s'exécute après elle et
trouve les en-têtes dans son répertoire de sortie. Une étape échoue en levant une `PluginException` avec un message ; ce
message, les lignes de `step.Log` et une sortie que l'étape n'a pas écrite sont signalés avec elle.

## Chargement

```cs
// MODULE.csx
plugins = Plugins.Define(LocalPlugin.From("plugins/com.example.tools.greeter-0.1.0.tazel.tar.xz"));
```

Tazel vérifie `tazel-plugin.json` (le groupe, le nom, la version SemVer, et une API des plugins qui a le MAJOR et, avant
1.0.0, le MINOR de celle de ce Tazel), demande à la politique de confiance si cette archive précise peut s'exécuter, l'extrait
une fois sous `.tazel/plugins/<sha256>` et vérifie les fichiers extraits à chaque utilisation. `Plugin.From`, un plugin de
Tazel Portal, est refusé : ce Tazel ne télécharge aucun plugin.

### Confiance

Un plugin ne s'exécute qu'une fois que vous lui faites confiance, par le SHA-256 de son archive : un autre build du même
plugin est un autre plugin.

```shell
tazel plugins trust plugins/com.example.tools.greeter-0.1.0.tazel.tar.xz
tazel plugins trust --allow-programs plugins/tool-runner.tazel.tar.xz   # its steps may run programs through Tazel
tazel plugins trusted                                                    # id, version, SHA-256, what each may do
tazel plugins untrust com.example.tools.greeter
```

La politique est `$TAZEL_HOME/User/trusted-plugins.txt`. Un plugin approuvé sans `--allow-programs` déclare des étapes, écrit
dans le journal et écrit les fichiers de ses propres étapes ; une étape qui demande à Tazel de lancer un programme échoue.

### Où les plugins s'exécutent

Tazel ne charge jamais un plugin. Il lit les assemblies du plugin seulement pour compiler les fichiers de projet du module
avec elles ; `tazel-plugin-host`, un processus livré avec Tazel, charge chaque plugin dans un contexte de chargement qui lui
est propre (les bibliothèques de deux plugins ne se heurtent donc pas, tandis que `Canonique.Tazel.PluginApi` et
`Canonique.Tazel.Dsl` sont partagées), exécute les fichiers BUILD.csx du module et les étapes qu'ils déclarent, et renvoie ce
qu'ils ont déclaré sous forme de données. Un processus qui meurt est relancé, trois fois au plus dans une commande, et rien de
ce qu'il a produit n'est repris.

**Sans la MicroVM, les plugins ne sont pas isolés.** `tazel-plugin-host` est un processus séparé pour les pannes, le
déchargement et un contrat stable, pas un bac à sable : un plugin s'exécute avec vos droits. Avec
`sandboxing-with-microvm: true`, ce Tazel ne peut pas encore isoler les builds ni les plugins dans la MicroVM
([microvm_fr-FR.md](microvm_fr-FR.md)) ; les commandes qui les exécuteraient s'arrêtent donc plutôt que de les lancer
sans bac à sable sur cette machine.
