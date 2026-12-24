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

function Extract([string]$name) {
    $pattern = "(?s)<!-- $name`:begin -->.*?``````\w*\r?\n(.*?)``````"
    $m = [regex]::Match($readme, $pattern)
    if (-not $m.Success) { throw "README marker '$name' not found - the quickstart moved without its check." }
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
$line = if ($Spt50) { 'SPT 5.0' } else { 'SPT 4.1' }
Write-Host "Quickstart check passed ($line): the README example and $($examples.Count) template(s) under $exampleFolder/ compile exactly as a reader would paste them."
exit 0
