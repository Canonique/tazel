<!-- SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com> -->
<!-- SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: CC-BY-4.0 AND CC0-1.0 -->

# Plugins

A plugin adds to what `BUILD.csx` files can declare. It is a .NET 10 class library made with the project SDK
`Canonique.Tazel.PluginSdk` and packed by `dotnet pack` into `$group.$name-$version.tazel.tar.xz`.

## Making a plugin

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

The SDK:

- targets `net10.0`, the runtime of Tazel;
- references `Canonique.Tazel.PluginApi` of its own version with `ExcludeAssets="runtime"` and `PrivateAssets="all"`:
  the plugin compiles against it, never ships it, and does not pass it on;
- stops the build when the group, the name or the SemVer version is missing or wrong;
- writes the group, name and version into the assembly as `TazelPluginAttribute`;
- makes `dotnet pack` write the archive and its `.sha256sums` instead of a `.nupkg`. The archive holds the plugin's
  assemblies and those of its `ProjectReference`s and `PackageReference`s, and `tazel-plugin.json`; the plugin API and
  the DSL are left out, whatever brought them.

## The plugin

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

- The entry assembly has one public class that implements `ITazelPlugin`, with a public constructor without parameters.
  Tazel creates it and calls `Apply` before the `BUILD.csx` files of the module run.
- `IPluginContext.Import` lets every `BUILD.csx` of the module use a namespace without a `using`; `Status` prints a line.
- The public types of the plugin's assemblies are there for `BUILD.csx` files to call.

## Steps

`Step.Declare(name, new() { ... })` declares a build step; a `BUILD.csx` may call it directly too, with
`using Canonique.Tazel.PluginApi.Steps;`.

| Setting | What it is |
| --- | --- |
| `Inputs` | files below the project file the step reads |
| `Outputs` | files the step writes, relative to its output directory |
| `Key` | text that changes what the step makes, such as its options |
| `Run` | the work: `(IStepContext step, CancellationToken cancel) => Task` |
| `Depends`, `Visibility`, `TargetConstraints`, `Tags` | as for every target |

A step runs again only when its key, an input, an output or what it depends on changed. A step may depend on an
executable the build makes; `step.Dependencies["//:gen"]` is its path, and `step.RunAsync` runs a program directly with
the environment of the actions. A C-family or Zig target that depends on a step runs after it and finds headers in its
output directory. A step fails by throwing `PluginException` with a message; that message, the lines of `step.Log`, and
an output the step did not write are reported with it.

## Loading

```cs
// MODULE.csx
plugins = Plugins.Define(LocalPlugin.From("plugins/com.example.tools.greeter-0.1.0.tazel.tar.xz"));
```

Tazel checks `tazel-plugin.json` (group, name, SemVer version, and a plugin API with the MAJOR and, before 1.0.0, the
MINOR of this Tazel's), asks the trust policy whether this exact archive may run, unpacks it once below
`.tazel/plugins/<sha256>` and checks the unpacked files every time it uses them. `Plugin.From`, a plugin of Tazel
Portal, is refused: this Tazel fetches no plugins.

### Trust

A plugin runs only once you trust it, by the SHA-256 of its archive: another build of the same plugin is another
plugin.

```shell
tazel plugins trust plugins/com.example.tools.greeter-0.1.0.tazel.tar.xz
tazel plugins trust --allow-programs plugins/tool-runner.tazel.tar.xz   # its steps may run programs through Tazel
tazel plugins trusted                                                    # id, version, SHA-256, what each may do
tazel plugins untrust com.example.tools.greeter
```

The policy is `$TAZEL_HOME/User/trusted-plugins.txt`. A plugin trusted without `--allow-programs` declares steps, logs
and writes the files of its own steps; a step that asks Tazel to run a program fails.

### Where plugins run

Tazel never loads a plugin. It reads the plugin's assemblies only to compile the module's project files against them;
`tazel-plugin-host`, a process that comes with Tazel, loads each plugin into a load context of its own (so two
plugins' libraries do not clash, while `Canonique.Tazel.PluginApi` and `Canonique.Tazel.Dsl` are shared), runs the
module's BUILD.csx files and the steps they declare, and sends back what they declared as data. A worker that dies is
started again, at most three times in a command, and nothing it made is taken.

**Without the MicroVM, plugins are not isolated.** `tazel-plugin-host` is a separate process for crashes, unloading and
a stable contract, not a sandbox: a plugin runs with your permissions. With `sandboxing-with-microvm: true`, this
Tazel cannot yet isolate builds or plugins in the MicroVM ([microvm.md](microvm.md)), so commands that would run them
stop rather than execute them unsandboxed on this machine.
