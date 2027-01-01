# SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
# SPDX-License-Identifier: MIT

# Runs commands with a published Tazel for Windows, through its client in C and through the .NET client, and compares the times.

param([Parameter(Mandatory)][string] $Tazel)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$client = Join-Path $Tazel 'tazel.exe'
$net = Join-Path $Tazel 'tazel-net.exe'
$module = Join-Path ([IO.Path]::GetTempPath()) "tazel-client-$PID"
New-Item -ItemType Directory $module | Out-Null
Set-Content (Join-Path $module 'MODULE.csx') @'
using Canonique.Tazel.Dsl.Module.Prelude;
module = Module.Define(new() { Group = "com.example", Name = "sample", Version = "1.0.0" });
'@
Set-Content (Join-Path $module 'BUILD.csx') @'
using Canonique.Tazel.Dsl.Build.Prelude;
CC.StaticLibrary("hello", new() { Sources = ["hello.c"] });
'@

function Assert-Equal($Expected, $Actual, $What) {
    if ("$Expected" -ne "$Actual") { throw "${What}: expected '$Expected', got '$Actual'" }
}

function Measure-Median($Program) {
    $times = foreach ($run in 1..15) { (Measure-Command { & $Program query //... | Out-Null }).TotalMilliseconds }
    [math]::Round(($times | Sort-Object)[7], 1)
}

Push-Location $module
try {
    & $client version
    Assert-Equal -Expected 0 -Actual $LASTEXITCODE -What 'the status of version'
    & $client query //... 2>&1 | Out-Host
    $status = & $client dotnet daemon start
    "daemon: $status"
    Assert-Equal -Expected '//:hello' -Actual (& $client query //...) -What 'the output of query'
    & $client query '--no-such-option' //... 2>&1 | Out-Null
    Assert-Equal -Expected 2 -Actual $LASTEXITCODE -What 'the status of a wrong option'
    & $client query //none:none 2>&1 | Out-Null
    Assert-Equal -Expected 1 -Actual $LASTEXITCODE -What 'the status of a target that is not there'

    $own = Measure-Median -Program $client
    $dotnet = Measure-Median -Program $net
    "query //... in the daemon, median of 15: client in C $own ms, .NET client $dotnet ms"
    if ($own -ge $dotnet) { throw 'the client in C is not faster: does it reach the daemon?' }
}
finally {
    & $client dotnet daemon terminate
    Pop-Location
    Remove-Item -Recurse -Force $module
}
