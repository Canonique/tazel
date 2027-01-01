# SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
# SPDX-License-Identifier: MIT

# Publishes Tazel for Windows with its client in C, which MSVC compiles: helpers/publish-windows.ps1 -Rid win-x64 -Output <directory>

param(
    [Parameter(Mandatory)][ValidateSet('win-x64', 'win-arm64')][string] $Rid,
    [Parameter(Mandatory)][string] $Output
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$where = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$component = $Rid -eq 'win-arm64' ? 'Microsoft.VisualStudio.Component.VC.Tools.ARM64' : 'Microsoft.VisualStudio.Component.VC.Tools.x86.x64'
$studio = & $where -latest -products '*' -requires $component -property installationPath
if (-not $studio) { throw "there is no MSVC with $component" }

$script = Join-Path $studio ($Rid -eq 'win-arm64' ? 'VC/Auxiliary/Build/vcvarsamd64_arm64.bat' : 'VC/Auxiliary/Build/vcvars64.bat')
# The variables that the script of MSVC sets hold for this process alone. Platform is one of them, and MSBuild would take it for its own.
cmd.exe /d /c "`"$script`" >nul && set" | ForEach-Object {
    $name, $value = $_ -split '=', 2
    if ($name -and $name -ne 'Platform') { Set-Item -LiteralPath "env:$name" -Value $value }
}

dotnet publish src/Canonique.Tazel -c Release -r $Rid --self-contained false -p:PublishReadyToRun=true -p:TazelClientCompiler=cl -o $Output
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
