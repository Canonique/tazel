<!-- translation-of: project-files.md sha256:aa504b45637182a807d89ddedc3ddf8e724b6596857ac1eaf10854b547155064 -->
<!-- SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com> -->
<!-- SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: CC-BY-4.0 AND 0BSD -->

# Fichiers de projet

[English](project-files.md)

Un module est un répertoire avec un `MODULE.csx`. Chaque répertoire en dessous qui a un `BUILD.csx` est un paquet ; un
répertoire qui a son propre `MODULE.csx` est un autre module et ne fait pas partie de celui-ci. Les deux fichiers sont des
scripts C#, que Tazel exécute avec le moteur de scripts C# de Roslyn ; rien d'autre n'est à installer. Chaque fichier de projet
voit `Canonique.Tazel.Dsl.Common` (plateformes, `Glob`, `Visibility`, `TestSize`, tailles) sans `using`.

Le fichier de projet d'un paquet est `BUILD.csx`, cherché en respectant la casse sur tous les systèmes ; aucun autre nom n'en est
un. Un répertoire dont le fichier de projet porte un nom antérieur (`BUILD.tzl`, `BUILD.tazel`, `BUILD` ou `Tazel.build`) arrête
le build avec un message ; `tazel limited-time C#` les renomme, jusqu'à Tazel 1.0.0 (voir plus bas).

Un fichier de projet est compilé une fois et gardé tant que son texte ne change pas. Il ne peut donc pas charger un autre fichier
avec `#load` ni un assembly avec `#r`, dont les changements passeraient inaperçus : les deux sont une erreur. Le code commun à
plusieurs fichiers de projet va dans un plugin ([Plugins](plugins_fr-FR.md)).

## MODULE.csx

```cs
using System;
using Canonique.Tazel.Dsl.Module.Prelude;

module = Module.Define(new() {
    Group = "com.example",
    Name = "greeter",
    Version = "1.2.0",                         // SemVer
    Description = "Greets people.",
    Authors = ["Leitwolf"],
    License = "MIT",                           // an SPDX expression
    Readme = "README.md",                      // the default
    Compatibility = TazelVersion.AtLeast(0, 1) // the Tazel versions it builds with; PATCH may be left out
});

dependencies = Dependencies.Define(
    LocalModule.From(new() {
        Name = "local-lib",                    // its labels: @local-lib//:x
        Include = "deps/local.tazel.tar.xz",   // one archive, no glob
        Sha256 = "<sha256>"                    // or Sha256Sums = "deps/local.tazel.tar.xz.sha256sums"
    })
);

moduleArchive = ModuleArchive.Define(new() {
    Push = false,
    Exclude = [new Glob("docs/**"), "legacy/code.cpp"] // left out of the archive of tazel package
});

cache = Cache.Define(new() { Local = true });  // Local = false runs every action every time

execution = Execution.Define(new() { Jobs = 8, KeepGoing = false });

toolchains = Toolchains.Define("//toolchains:clang");
```

- `License` est une expression de licence SPDX, vérifiée par rapport à la liste des licences SPDX 3.29.0 livrée avec Tazel
  ([Empaquetage](packaging_fr-FR.md)) : des identifiants de la liste sans égard à la casse, joints par `AND` et `OR`, une
  exception après `WITH`, des parenthèses autour d'un groupe et `+` pour une version ou une version ultérieure, par exemple
  `MIT OR Apache-2.0` ou `GPL-2.0-or-later WITH Classpath-exception-2.0`. Une licence à vous est `LicenseRef-<name>`. Un
  identifiant obsolète est refusé avec ce qui le remplace (`GPL-2.0` devient `GPL-2.0-only` ou `GPL-2.0-or-later`), comme
  `error[E0509]`. Une licence qui n'est pas dans la liste peut aussi être nommée ; `tazel push` dit alors quels identifiants de la
  liste sont proches, et demande `LicenseFile`.
- `LicenseFile` est le fichier de la licence dans le module, pour une licence qui n'est pas dans la liste. `Homepage` et
  `GitRepository` sont des adresses `https`. Ce qu'il faut à un module pour être publié est dans
  [Publier un module](commands_fr-FR.md#publier-un-module) ; rien de cela n'est nécessaire pour le construire.
- La `Version` d'une dépendance (`Module.From`) est une version ou un intervalle NuGet, lu comme NuGet le lit : `1.2.0` veut dire
  1.2.0 ou plus, `[1.2.0]` exactement 1.2.0, `[1.2.0, 2.0.0)` un intervalle, `1.*` les versions 1.x et `1.2.*` les 1.2.x. Le
  solveur Z3 choisit, parmi les versions que toutes les demandes permettent, la plus haute de chaque module dans l'ordre
  `group:module`, après avoir retenu le moins de modules possible.
- `TazelVersion` a `Exactly`, `AtLeast`, `GreaterThan`, `AtMost`, `LessThan` et `Between`, qui comprend les deux bornes. Un Tazel
  hors de l'intervalle s'arrête en donnant l'intervalle et sa propre version.
- Une dépendance est un `LocalModule` ou, avec `Module.From`, un module d'un registre
  ([Commandes](commands_fr-FR.md#tazel-portal-registry)). Tazel vérifie son archive par son SHA-256 et l'extrait une fois sous
  `.tazel/`. Ses cibles publiques sont `@name//dir:x`.
- `plugins` charge des archives locales de plugins ([Plugins](plugins_fr-FR.md)).
- `Cache.Remote` est un cache distant, avec sa `PublicKey` et sa `SigningKey` ([Cache distant](remote-cache_fr-FR.md)).
  `Execution.Remote` est un serveur de la Remote Execution API qui exécute les actions hermétiques. Tazel lit `Execution.Memory`
  et dit, par un avertissement, qu'il n'en tient pas compte.

## BUILD.csx

```cs
using System;
using System.Collections.Generic;
using Canonique.Tazel.Dsl.Build.Prelude;

var math = CC.StaticLibrary("math", new()
{
    Sources = new Glob("src/math/*.cpp", exclude: ["src/math/experimental_*.cpp"]),
    Headers = new Glob("include/math/*.hpp"),
    TextualHeaders = ["include/math/details.inl"],
    IncludeDirectories = ["include"],
    CompilerOptions = ["-Wall"],               // every file
    CCompilerOptions = ["-std=c17"],           // .c and .m files
    CppCompilerOptions = ["-std=c++23"],       // .cpp, .cc, .cxx and .mm files
    PreprocessorDefinitions = ["MATH_API=1"],  // this target and its dependents
    LocalPreprocessorDefinitions = ["MATH_BUILD=1"],
    LinkerOptions = ["-lm"],                   // a library's go to whatever links it
    AlwaysLink = false,
    Features = [CC.Enable("warnings")],
    Visibility = Visibility.Public
});

CC.SharedLibrary("greeter_shared", new()
{
    Sources = ["src/greeting.cpp", "src/legacy.c"],
    Depends = ["//:math"],
    LibraryVersion = new Version(1, 2, 0),     // libgreeter_shared.so.1.2.0, with the soname libgreeter_shared.so.1
    TargetConstraints = [Platform.LinuxAmd64]
});

CC.Executable("greeter", new()
{
    Sources = ["src/main.cpp"],
    Depends = ["//:math", ":greeter_shared"],
    LinkerOptions = Build.Mode == BuildMode.Release ? ["-s"] : [],
    LinkingMode = LinkingMode.PreferStatic,    // PreferShared, FullyStatic
    RuntimeData = ["assets/messages.txt"],
    Arguments = ["--language", "en"],
    EnvironmentVariables = new() { ["GREETER_MODE"] = "cli" },
    StampBuildInformation = true               // TAZEL_BUILD_LABEL and TAZEL_BUILD_VERSION
});

CC.Test("math_test", new()
{
    Sources = ["tests/math_test.cpp"],
    Depends = ["//:math", "@catch3//:main"],
    TestSize = TestSize.Small,                 // Small, Medium, Large, Enormous: 1, 5, 15, 60 minutes
    Timeout = TimeSpan.FromMinutes(2),
    Flaky = false,                             // true: a failure runs again, up to three times
    ShardCount = 2,                            // TEST_TOTAL_SHARDS and TEST_SHARD_INDEX
    InheritedEnvironmentVariables = ["HOME"],
    // From the pool of --local-resources: it starts when all of it is free; default one CPU.
    Resources = new() { Cpus = 2, Memory = 512L.Mebibytes(), Custom = new() { ["GPU"] = 1 } }
});
```

- **Fichiers.** Une chaîne est un chemin sous le fichier de projet ; `new Glob(pattern, exclude: [...])` est un motif, avec `*`,
  `?` et `**`. Un glob laisse de côté les fichiers cachés et les sous-paquets. Les listes peuvent mêler les deux.
- **Étiquettes.** `//:x` est la cible `x` du `BUILD.csx` de la racine, `//dir:x` celle de `dir/BUILD.csx`, `:x` celle du même
  fichier, `@name//dir:x` celle d'une dépendance. `Depends` accepte aussi la valeur qu'une déclaration a renvoyée.
- **Visibilité.** `Private` (par défaut) est ce fichier seulement, `Module` tous les paquets du module, `Public` aussi les modules
  qui en dépendent.
- **Plateformes.** `TargetConstraints` nomme les plateformes pour lesquelles une cible se construit ; sans lui, toutes, sauf que
  les cibles `ObjectiveC` se construisent pour les deux plateformes macOS. `//...` laisse de côté une cible qui ne se construit pas
  pour la plateforme de la commande, avec toutes les cibles qui en dépendent, et dit combien ; la nommer est une erreur.
  `Tags = ["manual"]` tient aussi une cible hors de `//...`.
- **Les conditions** sont du C# : `Build.Mode` (`BuildMode.Debug`, `Release`), `Build.Platform`, `Build.OS`, `Build.Arch`.
- **Les en-têtes** d'une cible se trouvent sous la racine de son module et sous ses `IncludeDirectories`, pour elle et pour ce qui
  en dépend. Une entrée est un chemin sous le paquet, ou `"."` pour le répertoire du paquet lui-même.

### Objective-C

```cs
ObjectiveC.StaticLibrary("objc_core", new()
{
    Sources = ["objc/Greeter.m", "objc/GreeterExtension.mm"],
    Headers = ["objc/Greeter.h"],
    NonAutomaticReferenceCountingSources = ["objc/LegacyMemory.m"], // every other file has ARC
    EnableClangModules = true,
    ModuleName = "GreeterCore",
    ModuleMap = "objc/module.modulemap",
    SdkFrameworks = ["Foundation"],
    WeakSdkFrameworks = ["Metal"],
    SdkDynamicLibraries = ["z"],
    Visibility = Visibility.Public
});

ObjectiveC.Executable("objc_greeter", new()
{
    Sources = ["objc/main.m"],
    Depends = ["//:objc_core"],
    Bundle = new() { Identifier = "com.example.greeter", InfoPlist = "objc/Info.plist" }
});

ObjectiveC.Test("objc_core_test", new()
{
    Sources = ["objc/tests/GreeterTests.m"],
    Depends = ["//:objc_core"],
    SdkFrameworks = ["Foundation", "XCTest"],
    TestRunner = ObjectiveCTestRunner.XCTest
});
```

Les cibles `CC` acceptent aussi `SdkFrameworks`, `WeakSdkFrameworks` et `SdkDynamicLibraries`. Ce Tazel construit un exécutable
qui a un `Bundle` comme un simple programme, et lance chaque test comme un exécutable jugé par son code de sortie.

### Zig

```cs
Zig.Module("zig_core", new() { RootSourceFile = "zig/core.zig", Visibility = Visibility.Public });

Zig.StaticLibrary("zig_math", new()
{
    RootSourceFile = "zig/math.zig",
    ModuleImports = new Dictionary<string, string> { ["core"] = "//:zig_core" },
    OptimizationMode = ZigOptimization.ReleaseSafe,   // Debug, ReleaseSafe, ReleaseFast, ReleaseSmall
    PositionIndependentCode = true,
    LinkCStandardLibrary = true
});

Zig.Executable("zig_greeter", new()
{
    RootSourceFile = "zig/main.zig",
    ModuleImports = new Dictionary<string, string> { ["core"] = "//:zig_core" },
    Depends = ["//:zig_math", math],                   // Zig libraries and C-family libraries
    CSources = ["zig/shim.c"],                         // compiled by zig, with the C options of the target
    ZigCompilerOptions = ["-fno-omit-frame-pointer"]
});

Zig.Test("zig_core_test", new() { RootSourceFile = "zig/core.zig", TestFilter = "parsing" });
```

- `Sources` nomme les fichiers que la racine importe, pour le cache ; sans lui, tous les fichiers `.zig` à côté du fichier racine et
  en dessous.
- `OptimizationMode` vaut par défaut `Debug` dans un build de débogage et `ReleaseSafe` dans un build de version.
- `EmitHeader` passe `-femit-h` ; les compilateurs zig depuis la 0.11 l'acceptent et n'écrivent aucun en-tête, et un build qui a
  besoin de l'en-tête s'arrête donc avec cette raison.

## Chaînes d'outils

Sous Linux, Tazel lie avec LLD quand il est installé et fonctionne avec le compilateur et les options de l'éditeur de liens, par
`-fuse-ld=lld` avant toutes les autres options de l'édition de liens. Un `-fuse-ld=` dans `LinkerOptions`, une fonctionnalité ou
`--linker-options` vient plus tard et décide donc. L'éditeur de liens du compilateur reste utilisé pour l'optimisation à l'édition
de liens, avec des scripts de l'éditeur de liens ou de version, avec `-L`, `-l:` ou une archive que le build ne produit pas, avec
une option qui contient un chemin, pour une chaîne d'outils d'une archive ou avec un `Sysroot`, et pour les autres plateformes.

Les chaînes d'outils se déclarent dans un `BUILD.csx`, d'ordinaire `toolchains/BUILD.csx`, et s'enregistrent par étiquette dans
`MODULE.csx`. Pour chaque famille, Tazel prend la première chaîne enregistrée qui s'exécute sur cette machine et construit pour la
plateforme de la commande. Sans elle, il utilise les outils de la machine (clang, puis gcc, puis `zig cc` ; zig), et seulement
quand la plateforme est celle de cette machine.

```cs
using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;

var warnings = CC.Feature("warnings", new()
{
    Enabled = true,
    FlagSets = [ new() { Actions = [CCAction.CCompile, CCAction.CppCompile], Flags = ["-Wall", "-Wextra"] } ]
});

var crossToArm = CC.Feature("linux-aarch64", new()
{
    Enabled = true,
    FlagSets =
    [
        new()
        {
            Actions = [CCAction.CCompile, CCAction.CppCompile, CCAction.CppLinkExecutable, CCAction.CppLinkSharedLibrary],
            Flags = ["--target=aarch64-linux-gnu", "--sysroot=/opt/sysroots/aarch64"]
        }
    ]
});

CC.Toolchain("clang-linux-aarch64", new()
{
    ExecutionPlatform = Platform.LinuxAmd64,
    TargetPlatform = Platform.LinuxAarch64,
    Tools = new() { CCompiler = "clang", CppCompiler = "clang++", Linker = "clang++", Archiver = "llvm-ar" },
    Features = [warnings, crossToArm]
});

Zig.Toolchain("zig", new()
{
    ExecutionPlatform = Platform.LinuxAmd64,
    TargetPlatform = Platform.LinuxAmd64,
    Tools = new() { Zig = "/opt/zig/zig" }
});
```

- Les actions sont `CCompile`, `CppCompile`, `ObjectiveCCompile`, `ObjectiveCppCompile`, `Assemble`, `CppLinkExecutable`,
  `CppLinkSharedLibrary` et `CppLinkStaticLibrary` (l'archiveur).
- La ligne de commande d'une compilation est : le compilateur, `-g` dans un build de débogage ou `-O2 -DNDEBUG` dans un build de
  version, les options des fonctionnalités activées, `-fPIC` pour les bibliothèques, les répertoires d'en-têtes et les macros,
  `CompilerOptions`, `CCompilerOptions` ou `CppCompilerOptions`, puis les options de la ligne de commande.
- Une fonctionnalité est active quand elle est `Enabled` ou que `--feature` la nomme, et inactive quand `--nofeature` la nomme ; les
  `Features` d'une cible l'emportent sur les deux.
- Les plateformes intégrées sont `LinuxAmd64` (`linux-amd64`), `LinuxAarch64`, `WindowsX64`, `WindowsArm64`, `MacOSX86_64`
  (`macos-x86_64`), `MacOSArm64`, `FreeBSDAmd64`, `FreeBSDAarch64`, `OpenBSDAmd64`, `OpenBSDAarch64`, `DragonFlyBSDAmd64`,
  `LinuxMuslAmd64`, `LinuxMuslAarch64`, `WindowsGnuX64` et `WindowsGnuArm64`.
- Une plateforme est un ensemble de valeurs de contraintes, une par réglage : `Os`, `Cpu`, `Abi` (`Gnu`, `Musl`, `Msvc`, `Mingw`,
  `None`) et les réglages qu'un module ajoute. Son identité est ses valeurs, jamais son nom : deux noms pour les mêmes valeurs sont
  une seule plateforme, avec un seul répertoire de sortie et un seul cache.
- Un module déclare ses propres plateformes, processeurs et réglages dans un BUILD.csx ; chacun est une cible avec une étiquette :

  ```cs
  // platforms/BUILD.csx
  var riscv64 = Cpu.Define("riscv64", new() { PointerBits = 64, Endian = Endian.Little, ClangTriple = "riscv64", ZigTarget = "riscv64" });
  var gpu = Constraint.Setting("gpu", defaultValue: "none");
  var cuda = Constraint.Value(gpu, "cuda");
  Platform.Define("board", new() { Os = Os.Linux, Cpu = riscv64, Abi = Abi.Musl, Constraints = [cuda] });
  ```

  `--platform=//platforms:board` construit pour elle ; `platforms = Platforms.Define(("board", "//platforms:board"));` dans
  MODULE.csx fait aussi fonctionner `--platform=board`. Une plateforme sans `Os` et `Cpu`, deux valeurs d'un même réglage, ou `Os`,
  `Cpu` ou `Abi` donnés dans `Constraints` sont une erreur de son BUILD.csx. Les `TargetConstraints` d'une cible acceptent des
  valeurs de contraintes aussi bien que des plateformes, et les conditions interrogent `Build.Platform.Has(cuda)`.
- Des dépendances peuvent passer à une autre configuration dans un même graphe : `Depends = [Exec("//tools:gen")]` construit un
  outil pour la plateforme d'exécution de l'hôte, et `Depends = [OnPlatform("//firmware:image", "board")]` construit une dépendance
  pour une plateforme nommée. `--platform=a,b` et `--mode=debug,release` prennent des listes séparées par des virgules pour
  construire ou tester une matrice en une seule fois (les combinaisons qui ne peuvent pas s'exécuter sur l'hôte sont signalées comme
  `built, not tested`). Un module peut aussi déclarer la matrice de ses versions publiées dans `MODULE.csx` avec
  `release = Release.Define(new() { Platforms = [...], Targets = ["//app"] });`.
- Une chaîne d'outils binaire peut venir d'une archive fixée par son SHA-256 (jamais un module) :

  ```cs
  var zig = Toolchain.Archive("https://ziglang.org/download/0.15.2/zig-x86_64-linux-0.15.2.tar.xz", "<sha256>");
  Zig.Toolchain("zig", new() { ExecutionPlatform = Platform.LinuxAmd64, TargetPlatform = Platform.LinuxMuslAmd64,
      Tools = new() { Zig = zig.File("zig") } });
  ```

  `File` et `Directory` nomment des chemins sous le répertoire racine de l'archive, partout où une chaîne d'outils prend un programme
  ou un `Sysroot`. Tazel télécharge l'archive (`.tar.xz`, `.tar.gz` ou `.zip`, en https) une fois dans
  `$TAZEL_HOME/Toolchains/<sha256>/`, la refuse si son SHA-256 ne correspond pas, et ne l'extrait que si aucune entrée ni aucun lien
  ne sort de son répertoire racine. Un lien physique devient une copie du fichier qu'il nomme, qui doit le précéder dans l'archive.
  `tazel toolchain fetch` les télécharge d'avance.
- Une chaîne d'outils convient à un build quand son `ExecutionPlatform` est celle de cette machine et que sa `TargetPlatform` a
  toutes les valeurs de la plateforme pour laquelle on construit. `tazel toolchain which --platform=<name>` dit laquelle prend chaque
  famille de langages, et pourquoi.
- Les plateformes BSD sont des plateformes pour lesquelles on construit : Tazel s'exécute sous Linux, macOS et Windows. Les
  compilateurs de cette machine ne construisent que pour elle ; une autre plateforme demande donc une chaîne d'outils enregistrée.
  zig apporte la libc de FreeBSD et d'OpenBSD : une `Zig.Toolchain` dont le `Zig` est le zig du PATH construit donc du Zig, du C et du
  C++ pour elles ; une `CC.Toolchain` pour elles nomme un compilateur qui les cible (zig cc le fait, enveloppé dans un script qui
  ajoute `-target aarch64-freebsd`). zig n'a pas de libc pour DragonFly BSD : pour `DragonFlyBSDAmd64`, il construit des bibliothèques
  statiques, et l'édition de liens demande une chaîne d'outils CC dont le compilateur a un sysroot de DragonFly.

## Depuis d'anciens fichiers de projet

Jusqu'à Tazel 1.0.0, `tazel limited-time C#` fait passer une arborescence de modules à ce que Tazel lit maintenant ; la commande est
retirée dans la 1.0.0 :

- chaque fichier de projet nommé `BUILD.tzl`, `BUILD.tazel`, `BUILD` ou `Tazel.build` sous le répertoire de travail devient
  `BUILD.csx` ;
- dans chaque `BUILD.csx`, une cible que `Depends` nomme par sa variable est écrite par son étiquette, et la variable est supprimée
  quand rien d'autre ne l'utilise ;
- dans chaque `BUILD.csx` et `MODULE.csx`, `Progmasoft.Tazel`, le nom des espaces de noms de Tazel avant la 0.8.0, devient
  `Canonique.Tazel`. Jusqu'à la 1.0.0, un fichier de projet qui a l'ancien nom fonctionne encore, et un build en avertit ; un plugin
  doit être reconstruit avec `Canonique.Tazel.PluginSdk`.

```cs
// before
var mathematics = CC.StaticLibrary("math", new() { Sources = ["math.cpp"] });
CC.Executable("app", new() { Sources = ["main.cpp"], Depends = [mathematics] });

// after
CC.StaticLibrary("math", new() { Sources = ["math.cpp"] });
CC.Executable("app", new() { Sources = ["main.cpp"], Depends = ["//:math"] });
```

La commande lit les fichiers avec Roslyn et n'en exécute aucun, et elle parcourt tous les répertoires sous le répertoire de travail,
sauf les répertoires cachés (`.tazel`, `.git`) et les liens, y compris les modules imbriqués, chaque paquet recevant ses étiquettes à
partir de la racine de son propre module. Elle vérifie tout avant d'écrire quoi que ce soit : deux fichiers de projet dans un même
répertoire, ou une cible nommée autrement que par une variable définie par une déclaration du même fichier (le résultat d'une
méthode, une variable d'une autre sorte), sont signalés et ne changent aucun fichier. Relancée, elle ne trouve rien à faire ; après une
exécution interrompue, un `BUILD.csx` qui contient déjà ce que devient l'ancien fichier est gardé, et l'ancien fichier supprimé.

## Réglages de build

Un `BUILD.csx` peut déclarer des réglages de build typés, qui font partie de la configuration du build (avec la plateforme et le mode)
et que la ligne de commande peut remplacer :

```cs
using Canonique.Tazel.Dsl.Build.Prelude;

Setting.Bool("self", defaultValue: true);
Setting.String("variant", defaultValue: "lite", allowed: ["lite", "full"]);
Setting.Int("level", defaultValue: 2, min: 0, max: 3);
Setting.List<string>("defines", defaultValue: []);
var ports = Setting.List<int>("ports", defaultValue: [8080]); // keeping the handle is optional
```

Lisez les réglages dans `BUILD.csx` avec `Build.Get<T>(label)` (relatif `:name`, absolu `//:name`, `//pkg:name` ou
`@dep//pkg:name`) ou par une variable conservée (`Build.Get(ports)`) :

```cs
if (Build.Get<bool>(":self"))
{
    CC.StaticLibrary("self_commands", new() { Sources = ["src/self.cpp"] });
}
```

Un `BUILD.csx` peut lire un réglage de n'importe quel paquet de son module, et l'ordre dans lequel les fichiers s'exécutent ne compte
pas. Celui qui lit un réglage d'un paquet qui ne s'est pas encore exécuté s'exécute de nouveau après lui ; il ne devrait donc faire que
des déclarations. Des paquets qui lisent des réglages les uns des autres sont une erreur.

Sur la ligne de commande (acceptés par `build`, `run`, `test`, `coverage`, `cquery`, `aquery`, `ide` et `toolchain which`), passez
`--//pkg:name=value`, `--//pkg:name:value`, `--//pkg:name` seul (`Bool` = true), `--no//pkg:name` (`Bool` = false), ou
`--@dep//pkg:name=value` (et `:value`, seul, `--no@dep//pkg:name`). `--//pkg:name value`, séparé par une espace, n'est pas accepté. Les
valeurs effectives différentes des valeurs par défaut entrent dans l'empreinte de la configuration, dans la clé du cache des scripts et
dans la sortie de `tazel cquery`.
