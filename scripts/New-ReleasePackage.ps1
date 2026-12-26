# Builds the library and stages release zips that install by extracting over
# the SPT folder. One run produces four: library and demo, each once for SPT
# 4.1 and once for SPT 5.0, the line in the file name. -Only packages one line
# alone. The version comes from Branding.cs - the one source.
#
# Packaging must not touch the live installation, and must not trust one
# either: the 4.1 builds run with DeployToSpt=false and the 5.0 builds with
# Deploy50=false, and each quickstart check runs against the freshly built DLL
# in an isolated staging structure - not against whatever happens to be
# deployed under the SPT root. An outside review caught both halves of this: a
# packaging run used to deploy as a side effect, and the check used to prove
# the wrong binary.
# Windows PowerShell 5.1 ships Microsoft.PowerShell.Archive 1.0.1.0, whose Compress-Archive
# writes ZIP entry names with backslashes; unzip on Linux and macOS then extracts file names
# instead of folders. PowerShell 7 writes the forward slashes the ZIP format requires.
#Requires -Version 7

[CmdletBinding()]
param(
    [string] $Configuration = 'Release',
    # The SPT 4.1 installation whose BepInEx and Unity assemblies the 4.1
    # builds borrow (read-only). Defaults like the csproj: three folders up.
    # The 5.0 builds take theirs from NuGet and need none.
    [string] $SptRoot = '',
    [ValidateSet('Both', 'Spt41', 'Spt50')]
    [string] $Only = 'Both'
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$package41 = $Only -ne 'Spt50'
$package50 = $Only -ne 'Spt41'
if ($package41) {
    if (-not $SptRoot) {
        $SptRoot = [IO.Path]::GetFullPath((Join-Path $repositoryRoot '..\..'))
    }
    if (-not (Test-Path (Join-Path $SptRoot 'BepInEx\core\BepInEx.dll'))) {
        throw "No BepInEx under '$SptRoot'. Pass -SptRoot pointing at an SPT 4.1 installation."
    }
}

$brandingPath = Join-Path $repositoryRoot 'WebOverlay\Branding.cs'
$branding = Get-Content -LiteralPath $brandingPath -Raw
if ($branding -notmatch 'PluginVersion\s*=\s*"([^"]+)"') {
    throw "PluginVersion was not found in Branding.cs."
}
$version = $Matches[1]
$artifactDirectory = Join-Path $repositoryRoot 'artifacts'

function Invoke-Build([string] $project, [string[]] $properties, [string] $what) {
    dotnet build (Join-Path $repositoryRoot $project) -c $Configuration @properties
    if ($LASTEXITCODE -ne 0) {
        throw "The $what build failed."
    }
}

# Stages $sources (repository-relative) and $texts (name -> content) into one
# plugin folder, holds the stage to exactly that list and zips it.
function New-CheckedArchive([string] $name, [string] $pluginFolder, [string[]] $sources, [hashtable] $texts) {
    $stageRoot = Join-Path $artifactDirectory $name
    $archivePath = Join-Path $artifactDirectory "$name.zip"
    if (Test-Path $stageRoot) { Remove-Item -Recurse -Force $stageRoot }
    if (Test-Path $archivePath) { Remove-Item -Force $archivePath }

    $relativeDirectory = "BepInEx\plugins\$pluginFolder"
    $pluginDirectory = Join-Path $stageRoot $relativeDirectory
    New-Item -ItemType Directory -Path $pluginDirectory -Force | Out-Null
    foreach ($source in $sources) {
        Copy-Item -LiteralPath (Join-Path $repositoryRoot $source) -Destination $pluginDirectory
    }
    foreach ($text in $texts.Keys) {
        Set-Content -LiteralPath (Join-Path $pluginDirectory $text) -Value $texts[$text] -Encoding UTF8
    }

    # The zip must contain exactly these files - never game or BepInEx assemblies.
    $expected = @(
        @($sources | ForEach-Object { Split-Path -Leaf $_ }) + @($texts.Keys) |
            ForEach-Object { "$relativeDirectory\$_" }
    )
    $actual = @(Get-ChildItem -Recurse -File $stageRoot | ForEach-Object {
        $_.FullName.Substring($stageRoot.Length + 1)
    })
    $unexpected = @($actual | Where-Object { $expected -notcontains $_ })
    $missing = @($expected | Where-Object { $actual -notcontains $_ })
    if ($unexpected.Count -gt 0 -or $missing.Count -gt 0) {
        throw "Manifest mismatch in $name. Unexpected: $($unexpected -join ', '). Missing: $($missing -join ', ')."
    }

    Compress-Archive -Path (Join-Path $stageRoot '*') -DestinationPath $archivePath -CompressionLevel Optimal
    Write-Host "Created $archivePath"
}

function Get-LibraryFiles([string] $output) {
    return @(
        "$output\Anvil-WebOverlay.dll",
        "$output\Anvil-WebOverlay.xml",
        'ThirdParty\WebView2\WebView2Loader.dll',
        'ThirdParty\WebView2\WebView2-LICENSE.txt',
        'ThirdParty\WebView2\WebView2-NOTICE.txt',
        'LICENSE'
    )
}

# The README ships inside an immutable zip, so its links must not follow a
# moving main: pin them to this release's tag. Only the staged copy - the
# repository file keeps pointing at main, which is what a browsing reader
# wants.
$readme = Get-Content -Raw (Join-Path $repositoryRoot 'README.md')
$readme = $readme.Replace('https://github.com/maschine34675/WebOverlay/blob/main/', "https://github.com/maschine34675/WebOverlay/blob/v$version/")
$readme = $readme.Replace('https://github.com/maschine34675/WebOverlay/tree/main/', "https://github.com/maschine34675/WebOverlay/tree/v$version/")
$readme = $readme.Replace('https://raw.githubusercontent.com/maschine34675/WebOverlay/main/', "https://raw.githubusercontent.com/maschine34675/WebOverlay/v$version/")

# The demo ships as its own zip: it is a try-it-out plugin plus reference
# source, not something every player should install.
function Get-DemoReadme([string] $line, [string] $sourceNote, [string] $inGameNote = '') {
    return @"
Anvil-WebOverlay demo plugin, the build for SPT $line.

Requires the Anvil-WebOverlay library for SPT $line (install its zip first).
In game: F10 toggles an interactive panel, F11 a transparent click-through
HUD, F8 an interactive glass panel, F7 a Three.js WebGL cube following the
player camera. The glass panel (1.13.0) has an image cursor on its buttons, lets
the mouse through to the game while the game holds it, and F9 forces that
click-through and releases it again.
$inGameNote$sourceNote
cube.html is the Three.js page (the DLL embeds it together with three.min.js,
which is Three.js r149 under the MIT license in three-LICENSE.txt).
"@
}

# The README promises quickstarts that compile as pasted; a release that breaks
# that promise must not package. Each check runs against an isolated SPT-shaped
# structure holding the DLL just built, so it proves the artifact being
# released, and packaging can never write into a game folder.
if ($package41) {
    Invoke-Build 'WebOverlay\WebOverlay.csproj' @("-p:SptRoot=$SptRoot", '-p:DeployToSpt=false') 'SPT 4.1 library'
    $output = "WebOverlay\bin\$Configuration"

    # For 4.1 the game and BepInEx assemblies are borrowed read-only from the
    # real installation.
    $checkRoot = Join-Path ([IO.Path]::GetTempPath()) 'weboverlay-release-check'
    if (Test-Path $checkRoot) { Remove-Item -Recurse -Force $checkRoot }
    New-Item -ItemType Directory -Path (Join-Path $checkRoot 'BepInEx\core') -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $checkRoot 'BepInEx\plugins\Anvil-WebOverlay') -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $checkRoot 'EscapeFromTarkov_Data\Managed') -Force | Out-Null
    Copy-Item (Join-Path $SptRoot 'BepInEx\core\BepInEx.dll') (Join-Path $checkRoot 'BepInEx\core')
    foreach ($assembly in 'UnityEngine.dll', 'UnityEngine.CoreModule.dll', 'UnityEngine.InputLegacyModule.dll') {
        Copy-Item (Join-Path $SptRoot "EscapeFromTarkov_Data\Managed\$assembly") (Join-Path $checkRoot 'EscapeFromTarkov_Data\Managed')
    }
    Copy-Item (Join-Path $repositoryRoot "$output\Anvil-WebOverlay.dll") (Join-Path $checkRoot 'BepInEx\plugins\Anvil-WebOverlay')
    Copy-Item (Join-Path $repositoryRoot "$output\Anvil-WebOverlay.xml") (Join-Path $checkRoot 'BepInEx\plugins\Anvil-WebOverlay')

    & (Join-Path $repositoryRoot 'tools\Check-Quickstart.ps1') -SptRoot $checkRoot
    if ($LASTEXITCODE -ne 0) {
        throw "The SPT 4.1 README quickstart no longer compiles - fix the example (or the API) before packaging."
    }

    New-CheckedArchive "Anvil-WebOverlay-v$version-SPT4.1" 'Anvil-WebOverlay' (Get-LibraryFiles $output) @{ 'README.md' = $readme }

    Invoke-Build 'WebOverlay.Demo\WebOverlay.Demo.csproj' @("-p:SptRoot=$SptRoot", '-p:DeployToSpt=false') 'SPT 4.1 demo'
    New-CheckedArchive "Anvil-WebOverlayDemo-v$version-SPT4.1" 'Anvil-WebOverlayDemo' @(
        "WebOverlay.Demo\bin\$Configuration\Anvil-WebOverlayDemo.dll",
        'WebOverlay.Demo\DemoPlugin.cs',
        'WebOverlay.Demo\web\cube.html',
        'WebOverlay.Demo\web\three-LICENSE.txt',
        'LICENSE'
    ) @{ 'README.txt' = (Get-DemoReadme '4.1' 'DemoPlugin.cs is the reference source for using the library from a mod;') }
}

if ($package50) {
    # Deploy50=false is passed so that an environment variable of that name
    # cannot turn a packaging run into a deploy.
    Invoke-Build 'WebOverlay50\WebOverlay50.csproj' @('-p:Deploy50=false') 'SPT 5.0 library'
    $output = "WebOverlay50\bin\$Configuration"

    # The 5.0 check builds its own isolated folder around this DLL.
    & (Join-Path $repositoryRoot 'tools\Check-Quickstart.ps1') -Spt50 -LibraryDll (Join-Path $repositoryRoot "$output\Anvil-WebOverlay.dll")
    if ($LASTEXITCODE -ne 0) {
        throw "The SPT 5.0 README quickstart no longer compiles - fix the example (or the API) before packaging."
    }

    New-CheckedArchive "Anvil-WebOverlay-v$version-SPT5.0" 'Anvil-WebOverlay' (Get-LibraryFiles $output) @{ 'README.md' = $readme }

    Invoke-Build 'WebOverlay.Demo50\WebOverlay.Demo50.csproj' @('-p:Deploy50=false') 'SPT 5.0 demo'
    New-CheckedArchive "Anvil-WebOverlayDemo-v$version-SPT5.0" 'Anvil-WebOverlayDemo' @(
        "WebOverlay.Demo50\bin\$Configuration\Anvil-WebOverlayDemo.dll",
        'WebOverlay.Demo\DemoPlugin.cs',
        'WebOverlay.Demo50\DemoDriver.cs',
        'WebOverlay.Demo50\DemoInGame.cs',
        'WebOverlay.Demo\web\cube.html',
        'WebOverlay.Demo\web\three-LICENSE.txt',
        'LICENSE'
    ) @{ 'README.txt' = (Get-DemoReadme '5.0' "DemoPlugin.cs, with DemoDriver.cs and DemoInGame.cs for what only SPT 5.0 has,`nis the reference source for using the library from a mod;" "Three more are in-game overlays (1.16.0), which the game itself draws, without`na window: F6 a panel that takes keyboard and mouse while it is shown, F5 a HUD,`nF3 a page on an object in the world in front of the camera. F3 needs the game's`nmain camera, which the main menu does not have. The demo's in-game overlays`nwere not run in exclusive fullscreen.`n") }
}
