<#
.SYNOPSIS
  Proves the README quickstart compiles exactly as a reader would paste it.

.DESCRIPTION
  The README promises a quickstart that "compiles and runs as pasted". A
  promise like that rots silently: the API moves, the example does not, and
  the first person to notice is a stranger with six compiler errors - which
  is exactly what an outside assessment found in the example this one
  replaced.

  So the example is not trusted, it is extracted. This script reads the two
  marked blocks out of README.md - the csproj reference ItemGroup and the
  plugin source - writes them into a scratch project verbatim, and builds it
  against the assemblies of a real SPT installation, including the built
  library DLL the reference block itself points at. If a reader cannot paste
  the quickstart, this exits 1 and the release process stops.

  Run it after building the library (the reference block points at the
  deployed DLL under the SPT root, which a normal build refreshes).

  With -Spt50 it does the same for SPT 5.0 instead: the two quickstart50 blocks
  of README.md and the templates under examples/spt50/, as a net10.0 project
  that restores its packages through the repository's nuget.config. No game
  folder is needed: the script copies the built 5.0 library DLL (and its XML)
  into a temporary SPT-shaped folder and points SptRoot there. -SptRoot is not
  used in this mode.

  -Spt50 also compiles code from the documents: the quickstart50-ingame block of
  README.md, the api50-* and migration50-factory blocks of docs/API.md, and the
  gate additions of docs/SOFT-DEPENDENCY.md (migration50-gate-*), put into a
  copy of examples/spt50/WebOverlayGate.cs at its splice markers. That spliced
  gate is built on its own and checked with tools/Audit-SoftDependency.ps1,
  with the Mono.Cecil that the restore brought in.

.EXAMPLE
  ./tools/Check-Quickstart.ps1              # SptRoot inferred like the csproj
  ./tools/Check-Quickstart.ps1 -SptRoot D:\SPT41
  ./tools/Check-Quickstart.ps1 -Spt50       # after building WebOverlay50
#>
param(
    [string]$SptRoot = '',
    [switch]$Spt50,
    # -Spt50 only: the 5.0 library DLL to compile against.
    [string]$LibraryDll = ''
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
if ($Spt50) {
    if (-not $LibraryDll) { $LibraryDll = Join-Path $repo 'WebOverlay50/bin/Release/Anvil-WebOverlay.dll' }
    if (-not (Test-Path -LiteralPath $LibraryDll)) {
        throw "No 5.0 library at '$LibraryDll'. Build WebOverlay50 first or pass -LibraryDll."
    }
    $LibraryDll = (Resolve-Path -LiteralPath $LibraryDll).ProviderPath
} else {
    if (-not $SptRoot) {
        # Same convention as the library csproj: three folders above the project.
        $SptRoot = [IO.Path]::GetFullPath((Join-Path $repo '..\..'))
    }
    if (-not (Test-Path (Join-Path $SptRoot 'BepInEx\core\BepInEx.dll'))) {
        throw "No BepInEx under '$SptRoot'. Pass -SptRoot pointing at an SPT installation."
    }
}

$readme = Get-Content -Raw (Join-Path $repo 'README.md')

function Extract([string]$name, [string]$text = $readme, [string]$source = 'README') {
    $pattern = "(?s)<!-- $name`:begin -->.*?``````\w*\r?\n(.*?)``````"
    $m = [regex]::Match($text, $pattern)
    if (-not $m.Success) { throw "$source marker '$name' not found - the quickstart moved without its check." }
    return $m.Groups[1].Value
}

$prefix = if ($Spt50) { 'quickstart50' } else { 'quickstart' }
$itemGroup = Extract "$prefix-csproj"
$plugin = Extract "$prefix-plugin"

$work = Join-Path ([IO.Path]::GetTempPath()) "weboverlay-$prefix-check"
if (Test-Path $work) { Remove-Item -Recurse -Force $work }
New-Item -ItemType Directory -Path $work | Out-Null

Set-Content -Path (Join-Path $work 'Plugin.cs') -Value $plugin -Encoding UTF8

# The examples are copy templates and rot the same way the quickstart did,
# so they are held to the same standard: compiled, verbatim, every packaging
# run.
$exampleFolder = if ($Spt50) { 'examples/spt50' } else { 'examples' }
$examples = Get-ChildItem (Join-Path $repo $exampleFolder) -Filter '*.cs'
foreach ($example in $examples) {
    Copy-Item $example.FullName (Join-Path $work $example.Name)
}

$framework = 'net472'
$referenceAssemblies = '<PackageReference Include="Microsoft.NETFramework.ReferenceAssemblies" Version="1.0.3" PrivateAssets="All" />'
if ($Spt50) {
    $framework = 'net10.0'
    $referenceAssemblies = ''
    # The README block points at $(SptRoot); give it one that holds the library.
    $SptRoot = Join-Path $work 'spt'
    $pluginFolder = Join-Path $SptRoot 'BepInEx/plugins/Anvil-WebOverlay'
    New-Item -ItemType Directory -Path $pluginFolder -Force | Out-Null
    Copy-Item -LiteralPath $LibraryDll (Join-Path $pluginFolder 'Anvil-WebOverlay.dll')
    $xml = [IO.Path]::ChangeExtension($LibraryDll, '.xml')
    if (Test-Path -LiteralPath $xml) { Copy-Item -LiteralPath $xml (Join-Path $pluginFolder 'Anvil-WebOverlay.xml') }
    Copy-Item (Join-Path $repo 'nuget.config') (Join-Path $work 'nuget.config')

    # Code that only the documents hold.
    $api = Get-Content -Raw (Join-Path $repo 'docs/API.md')
    $soft = Get-Content -Raw (Join-Path $repo 'docs/SOFT-DEPENDENCY.md')
    Set-Content (Join-Path $work 'InGameQuickstart.cs') (Extract 'quickstart50-ingame') -Encoding UTF8
    Set-Content (Join-Path $work 'PanelFactory.cs') (Extract 'migration50-factory' $api 'docs/API.md') -Encoding UTF8
    # The other in-game samples are members without a class: give each one,
    # with the log field they use.
    foreach ($sample in 'panel', 'hud', 'detached') {
        $body = Extract "api50-$sample" $api 'docs/API.md'
        $wrapped = @"
using System;
using BepInEx.Logging;
using UnityEngine;
using WebOverlay;

internal sealed class ApiSample_$sample
{
    private ManualLogSource Log;

$body
}
"@
        Set-Content (Join-Path $work "ApiSample_$sample.cs") $wrapped -Encoding UTF8
    }

    # The gate additions go into a copy of the template, which has the same
    # class name as the template itself: it is built in a folder of its own.
    $members = Extract 'migration50-gate-members' $soft 'docs/SOFT-DEPENDENCY.md'
    $create = Extract 'migration50-gate-create' $soft 'docs/SOFT-DEPENDENCY.md'
    $gate = Get-Content -Raw (Join-Path $repo 'examples/spt50/WebOverlayGate.cs')
    $createPattern = '(?s)// overlay-create:begin.*?// overlay-create:end'
    if ($gate -notmatch $createPattern -or -not $gate.Contains('// more-members')) {
        throw 'examples/spt50/WebOverlayGate.cs lost its splice markers.'
    }
    $gate = [regex]::Replace($gate, $createPattern, { $create })
    $gate = $gate.Replace('// more-members', $members)
    $gated = Join-Path $work 'gated'
    New-Item -ItemType Directory -Path $gated | Out-Null
    Set-Content (Join-Path $gated 'WebOverlayGate.cs') $gate -Encoding UTF8
}

$csproj = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>$framework</TargetFramework>
    <LangVersion>latest</LangVersion>
    <SptRoot>$SptRoot</SptRoot>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
    <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
  </PropertyGroup>
  <ItemGroup>
    $referenceAssemblies
    <Compile Include="*.cs" />
  </ItemGroup>
$itemGroup
</Project>
"@
Set-Content -Path (Join-Path $work 'Quickstart.csproj') -Value $csproj -Encoding UTF8

$output = & dotnet build (Join-Path $work 'Quickstart.csproj') -c Release --nologo -v quiet 2>&1
if ($LASTEXITCODE -ne 0) {
    Write-Host "Quickstart check FAILED - the README example or a template under $exampleFolder/ does not compile as pasted:" -ForegroundColor Red
    $output | ForEach-Object { Write-Host "  $_" }
    exit 1
}
if ($Spt50) {
    Set-Content -Path (Join-Path $gated 'Quickstart.csproj') -Value $csproj -Encoding UTF8
    $output = & dotnet build (Join-Path $gated 'Quickstart.csproj') -c Release --nologo -v quiet 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Host "Quickstart check FAILED - the gate with the additions of docs/SOFT-DEPENDENCY.md does not compile:" -ForegroundColor Red
        $output | ForEach-Object { Write-Host "  $_" }
        exit 1
    }
    $assets = Get-Content -Raw (Join-Path $gated 'obj/project.assets.json')
    $cecil = [regex]::Match($assets, '"Mono\.Cecil/([0-9.]+)"')
    if (-not $cecil.Success) { throw 'The restore brought no Mono.Cecil, so the gate cannot be audited.' }
    $packages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget/packages' }
    $cecilPath = Join-Path $packages "mono.cecil/$($cecil.Groups[1].Value)/lib/netstandard2.0/Mono.Cecil.dll"
    & (Join-Path $repo 'tools/Audit-SoftDependency.ps1') -AssemblyPath (Join-Path $gated 'bin/Release/Quickstart.dll') `
        -GateType 'YourMod.UI.WebOverlayGate' -CecilPath $cecilPath
    if ($LASTEXITCODE -ne 0) { exit 1 }
}
$line = if ($Spt50) { 'SPT 5.0' } else { 'SPT 4.1' }
Write-Host "Quickstart check passed ($line): the README example and $($examples.Count) template(s) under $exampleFolder/ compile exactly as a reader would paste them."
if ($Spt50) {
    Write-Host 'Also compiled: the in-game samples of README.md and docs/API.md, and the gate additions of docs/SOFT-DEPENDENCY.md, which passed the soft-dependency audit.'
}
exit 0
