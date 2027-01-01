<!-- SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com> -->
<!-- SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: CC-BY-4.0 AND 0BSD -->

# Project files

A module is a directory with a `MODULE.csx`. Each directory below it with a `BUILD.csx` is a package; a directory with
a `MODULE.csx` of its own is another module and is not part of this one. Both files are C# scripts, run by Tazel with
the C# scripting of Roslyn; nothing else needs to be installed. Every project file sees `Canonique.Tazel.Dsl.Common`
(platforms, `Glob`, `Visibility`, `TestSize`, sizes) without a `using`.

A package's project file is `BUILD.csx`, looked up case-sensitively on every system; no other name is one. A
directory whose project file has an earlier name (`BUILD.tzl`, `BUILD.tazel`, `BUILD` or `Tazel.build`) stops the build
with a message; `tazel limited-time C#` renames them, until Tazel 1.0.0 (below).

A project file is compiled once and kept until its text changes. So it cannot bring in another file with `#load` or an assembly
with `#r`, whose changes would go unseen: both are an error. Code for several project files goes into a plugin
([Plugins](plugins.md)).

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

- `License` is an SPDX license expression, checked against the SPDX License List 3.29.0 that ships with Tazel
  ([Packaging](packaging.md)):
  identifiers of the list in any case, joined by `AND` and `OR`, an exception after `WITH`, parentheses around a
  group and `+` for a version or later, such as `MIT OR Apache-2.0` or
  `GPL-2.0-or-later WITH Classpath-exception-2.0`. A deprecated identifier is refused with what replaces it (`GPL-2.0`
  becomes `GPL-2.0-only` or `GPL-2.0-or-later`), as `error[E0509]`. A license that is not on the list may be named too;
  `tazel push` then says which identifiers of the list are close, and asks for `LicenseFile`.
- `LicenseFile` is the file of the license inside the module, for a license that is not on the list. `Homepage` and
  `GitRepository` are `https` addresses. What a module needs to be pushed is in
  [Pushing a module](commands.md#pushing-a-module); to be built it needs none of it.
- The `Version` of a dependency (`Module.From`) is a NuGet version or range, read as NuGet reads it: `1.2.0` means
  1.2.0 or later, `[1.2.0]` exactly 1.2.0, `[1.2.0, 2.0.0)` an interval, `1.*` the 1.x versions and `1.2.*` the 1.2.x
  ones. The Z3 resolver chooses, among the versions every request allows, the highest of each module in `group:module`
  order, after selecting as few modules as possible.
- `TazelVersion` has `Exactly`, `AtLeast`, `GreaterThan`, `AtMost`, `LessThan` and `Between`, which includes both
  ends. A Tazel outside the range stops with the range and its own version.
- A dependency is a `LocalModule` or, with `Module.From`, a module of a registry
  ([Commands](commands.md#tazel-portal-registry)). Tazel checks its archive against the SHA-256 and unpacks it once below
  `.tazel/`. Its public targets are `@name//dir:x`.
- `plugins` loads local plugin archives ([Plugins](plugins.md)).
- `Cache.Remote` is a remote cache, with its `PublicKey` and `SigningKey` ([Remote cache](remote-cache.md)).
  `Execution.Remote` is a server of the Remote Execution API that runs hermetic actions. Tazel reads `Execution.Memory`
  and says, as a warning, that it does not act on it.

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

- **Files.** A string is one path below the project file; `new Glob(pattern, exclude: [...])` is a pattern, with `*`,
  `?` and `**`. A glob leaves out hidden files and subpackages. Lists may mix both.
- **Labels.** `//:x` is target `x` of the root `BUILD.csx`, `//dir:x` of `dir/BUILD.csx`, `:x` of the same file,
  `@name//dir:x` of a dependency. `Depends` also takes the value a declaration returned.
- **Visibility.** `Private` (the default) is this file only, `Module` every package of the module, `Public` also the
  modules that depend on it.
- **Platforms.** `TargetConstraints` names the platforms a target builds for; without it, every platform, except that
  `ObjectiveC` targets build for the two macOS platforms. `//...` leaves out a target that does not build for the
  platform of the command, with every target that depends on it, and says how many it left out; naming it is an error.
  `Tags = ["manual"]` keeps a target out of `//...` as well.
- **Conditions** are C#: `Build.Mode` (`BuildMode.Debug`, `Release`), `Build.Platform`, `Build.OS`, `Build.Arch`.
- **Headers** of a target are found below the root of its module and below its `IncludeDirectories`, by it and by
  what depends on it. An entry is a path below the package, or `"."` for the package's own directory.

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

`CC` targets take `SdkFrameworks`, `WeakSdkFrameworks` and `SdkDynamicLibraries` too. This Tazel builds an executable
with a `Bundle` as a plain program, and runs every test as an executable judged by its exit status.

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

- `Sources` names the files the root imports, for the cache; without it, every `.zig` file beside the root file and
  below it.
- `OptimizationMode` defaults to `Debug` in a debug build and `ReleaseSafe` in a release build.
- `EmitHeader` passes `-femit-h`; the zig compilers since 0.11 accept it and write no header, so a build that needs the
  header stops with that reason.

## Toolchains

On Linux, Tazel links with LLD where it is installed and works with the compiler and the linker options, by `-fuse-ld=lld`
before all other flags of the link. A `-fuse-ld=` in `LinkerOptions`, a feature or `--linker-options` comes later, so it
decides. The compiler's own linker stays for link-time optimization, with linker or version scripts, with `-L`, `-l:` or an
archive that the build does not make, with a linker option that holds a path, for a toolchain of an archive or with a
`Sysroot`, and for other platforms.

Toolchains are declared in a `BUILD.csx`, usually `toolchains/BUILD.csx`, and registered by label in `MODULE.csx`.
For each family Tazel takes the first registered toolchain that runs on this machine and builds for the platform of
the command. Without one, it uses this machine's own tools (clang, then gcc, then `zig cc`; zig), and only when the
platform is this machine's.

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

- The actions are `CCompile`, `CppCompile`, `ObjectiveCCompile`, `ObjectiveCppCompile`, `Assemble`,
  `CppLinkExecutable`, `CppLinkSharedLibrary` and `CppLinkStaticLibrary` (the archiver).
- A command line of a compilation is: the compiler, `-g` in a debug build or `-O2 -DNDEBUG` in a release build, the
  flags of the features that are on, `-fPIC` for libraries, the include directories and macros, `CompilerOptions`,
  `CCompilerOptions` or `CppCompilerOptions`, and then the options of the command line.
- A feature is on when it is `Enabled`, or `--feature` names it, and off when `--nofeature` names it; a target's
  `Features` win over both.
- The built-in platforms are `LinuxAmd64` (`linux-amd64`), `LinuxAarch64`, `WindowsX64`, `WindowsArm64`, `MacOSX86_64`
  (`macos-x86_64`), `MacOSArm64`, `FreeBSDAmd64`, `FreeBSDAarch64`, `OpenBSDAmd64`, `OpenBSDAarch64`,
  `DragonFlyBSDAmd64`, `LinuxMuslAmd64`, `LinuxMuslAarch64`, `WindowsGnuX64` and `WindowsGnuArm64`.
- A platform is a set of constraint values, one per setting: `Os`, `Cpu`, `Abi` (`Gnu`, `Musl`, `Msvc`, `Mingw`,
  `None`) and the settings a module adds. Its identity is its values, never its name: two names for the same values
  are one platform, with one output directory and one cache.
- A module declares its own platforms, CPUs and settings in a BUILD.csx; each is a target with a label:

  ```cs
  // platforms/BUILD.csx
  var riscv64 = Cpu.Define("riscv64", new() { PointerBits = 64, Endian = Endian.Little, ClangTriple = "riscv64", ZigTarget = "riscv64" });
  var gpu = Constraint.Setting("gpu", defaultValue: "none");
  var cuda = Constraint.Value(gpu, "cuda");
  Platform.Define("board", new() { Os = Os.Linux, Cpu = riscv64, Abi = Abi.Musl, Constraints = [cuda] });
  ```

  `--platform=//platforms:board` builds for it; `platforms = Platforms.Define(("board", "//platforms:board"));` in
  MODULE.csx makes `--platform=board` work too. A platform without `Os` and `Cpu`, two values of one setting, or `Os`,
  `Cpu` or `Abi` given in `Constraints` is an error of its BUILD.csx. A target's `TargetConstraints` take constraint
  values as well as platforms, and conditions ask `Build.Platform.Has(cuda)`.
- Dependencies may transition to another configuration in one graph: `Depends = [Exec("//tools:gen")]` builds a tool
  for the host execution platform, and `Depends = [OnPlatform("//firmware:image", "board")]` builds a dependency for a
  named platform. `--platform=a,b` and `--mode=debug,release` take comma-separated lists to build or test a matrix in
  one invocation (combinations that cannot execute on the host are reported as `built, not tested`). A module may also
  declare its release matrix in `MODULE.csx` with `release = Release.Define(new() { Platforms = [...], Targets = ["//app"] });`.
- A binary toolchain can come from an archive pinned by its SHA-256 (never a module):

  ```cs
  var zig = Toolchain.Archive("https://ziglang.org/download/0.15.2/zig-x86_64-linux-0.15.2.tar.xz", "<sha256>");
  Zig.Toolchain("zig", new() { ExecutionPlatform = Platform.LinuxAmd64, TargetPlatform = Platform.LinuxMuslAmd64,
      Tools = new() { Zig = zig.File("zig") } });
  ```

  `File` and `Directory` name paths below the archive's top directory, wherever a toolchain takes a program or a
  `Sysroot`. Tazel downloads the archive (`.tar.xz`, `.tar.gz` or `.zip`, over https) once into
  `$TAZEL_HOME/Toolchains/<sha256>/`, refuses it unless its SHA-256 matches, and unpacks it only when no entry and no
  link leaves its top directory. A hard link becomes a copy of the file it names, which has to come before it in the
  archive. `tazel toolchain fetch` fetches them ahead of time.
- A toolchain fits a build when its `ExecutionPlatform` is this machine's and its `TargetPlatform` has every value of
  the platform built for. `tazel toolchain which --platform=<name>` says which one each language family takes, and why.
- The BSD platforms are platforms to build for: Tazel runs on Linux, macOS and Windows. This machine's own compilers
  build only for this machine, so another platform takes a registered toolchain. zig brings the libc of FreeBSD and
  OpenBSD, so a `Zig.Toolchain` whose `Zig` is the zig on PATH builds Zig, C and C++ for them; a `CC.Toolchain` for
  them names a compiler that targets them (zig cc does, wrapped in a script that adds `-target aarch64-freebsd`). zig
  has no libc for DragonFly BSD: for `DragonFlyBSDAmd64` it builds static libraries, and linking needs a CC toolchain
  whose compiler has a DragonFly sysroot.

## From earlier project files

Until Tazel 1.0.0, `tazel limited-time C#` moves a tree of modules to what Tazel reads now, and is removed in 1.0.0:

- every project file named `BUILD.tzl`, `BUILD.tazel`, `BUILD` or `Tazel.build` below the working directory becomes
  `BUILD.csx`;
- in every `BUILD.csx`, a target that `Depends` names by its variable is written as its label, and the variable is left
  out when nothing else uses it;
- in every `BUILD.csx` and `MODULE.csx`, `Progmasoft.Tazel`, the name of Tazel's namespaces before 0.8.0, becomes
  `Canonique.Tazel`. Until 1.0.0 a project file with the old name still works, and a build warns about it; a plugin has
  to be built again with `Canonique.Tazel.PluginSdk`.

```cs
// before
var mathematics = CC.StaticLibrary("math", new() { Sources = ["math.cpp"] });
CC.Executable("app", new() { Sources = ["main.cpp"], Depends = [mathematics] });

// after
CC.StaticLibrary("math", new() { Sources = ["math.cpp"] });
CC.Executable("app", new() { Sources = ["main.cpp"], Depends = ["//:math"] });
```

It reads the files with Roslyn and runs none of them, and it walks every directory below the working directory but
hidden ones (`.tazel`, `.git`) and links, through nested modules too, each package labelled from its own module's
root. It checks everything before it writes anything: two project files in one directory, or a target named in a way
that is not a variable set by a declaration of the same file (a method's result, a variable of another kind), is
reported and changes no file. Run again, it finds nothing to do; after an interrupted run, a `BUILD.csx` that already
holds what the earlier file becomes is kept and the earlier file removed.

## Build settings

A `BUILD.csx` can declare typed build settings that become part of the build configuration (alongside platform and
mode) and can be overridden on the command line:

```cs
using Canonique.Tazel.Dsl.Build.Prelude;

Setting.Bool("self", defaultValue: true);
Setting.String("variant", defaultValue: "lite", allowed: ["lite", "full"]);
Setting.Int("level", defaultValue: 2, min: 0, max: 3);
Setting.List<string>("defines", defaultValue: []);
var ports = Setting.List<int>("ports", defaultValue: [8080]); // keeping the handle is optional
```

Read settings inside `BUILD.csx` with `Build.Get<T>(label)` (relative `:name`, absolute `//:name`, `//pkg:name`, or
`@dep//pkg:name`) or through a kept handle (`Build.Get(ports)`):

```cs
if (Build.Get<bool>(":self"))
{
    CC.StaticLibrary("self_commands", new() { Sources = ["src/self.cpp"] });
}
```

A `BUILD.csx` may read a setting of any package of its module, and the order in which the files run does not matter. One that reads
a setting of a package that has not run yet runs again after it, so it should do nothing but declare. Packages that read
settings of each other are an error.

On the command line (accepted on `build`, `run`, `test`, `coverage`, `cquery`, `aquery`, `ide`, and `toolchain which`),
pass `--//pkg:name=value`, `--//pkg:name:value`, bare `--//pkg:name` (`Bool` = true), `--no//pkg:name` (`Bool` = false),
or `--@dep//pkg:name=value` (and `:value`, bare, `--no@dep//pkg:name`). Whitespace-separated `--//pkg:name value` is
not accepted. Non-default effective values are included in the configuration fingerprint, script cache key, and
`tazel cquery` output.
