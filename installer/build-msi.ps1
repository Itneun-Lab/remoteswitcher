# Builds dist\RemoteSwitcher-Setup-<version>.msi (per-user MSI) and its .sha256.
#
#   build-msi.ps1 [-Version x.y.z[-suffix]] [-UpdateTestFeed] [-SkipPublish]
#
# Without -Version the version comes from Directory.Build.props. -UpdateTestFeed builds a test app whose
# updater can be pointed at a local feed (never release such a build). -SkipPublish packages the existing
# publish\app again. Runs in Windows PowerShell 5.1 (build_installer.bat) and PowerShell 7 (release.yml);
# keep this file ASCII, 5.1 reads a script without a BOM in the ANSI code page.
param(
    [string]$Version,
    [switch]$UpdateTestFeed,
    [switch]$SkipPublish
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot

function Invoke-Checked([string]$what, [scriptblock]$command) {
    Write-Host "[*] $what"
    & $command
    if ($LASTEXITCODE) { throw "$what failed (exit code $LASTEXITCODE)" }
}

if (-not $Version) {
    $props = [xml][IO.File]::ReadAllText("$repo\Directory.Build.props")
    $Version = "$($props.Project.PropertyGroup.Version)".Trim()
}
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?$') { throw "Invalid version '$Version' (expected x.y.z or x.y.z-suffix)" }
# Windows Installer and the NSIS version resource only take the numeric part
$number = $Version.Split('-')[0]

$appDir = "$repo\publish\app"
$agentDir = "$repo\publish\agent"
$agentSetupDir = "$repo\publish\agent-setup"
$appExe = "$appDir\RemoteSwitcher.App.exe"
# The app reads the agent installer under this exact name (AgentInstallFolder, AgentUpdatePackage)
$agentSetup = "$appDir\agent\RemoteSwitcherAgent_Setup.exe"
# Test builds go to a folder of their own, under the name the test feed serves, so they are never taken for a release
$distDir = if ($UpdateTestFeed) { "$repo\dist\testfeed" } else { "$repo\dist" }
$msi = "$distDir\RemoteSwitcher-Setup-$Version.msi"
# Left beside publish\app by a test build, so -SkipPublish cannot package one as the other
$testMarker = "$repo\publish\app.testfeed"
$wix = "$repo\installer\tools\wix.exe"
$fragment = "$repo\installer\obj\AppFiles.wxs"
$wixpdb = "$repo\installer\obj\RemoteSwitcher.wixpdb"

# WiX resolves relative source paths and its extension cache (.wix) against the current folder
Push-Location -LiteralPath $repo
try {
    Write-Host "[*] RemoteSwitcher $Version"

    if ($SkipPublish) {
        Write-Host '[*] Skipping publish, packaging the existing publish\app'
        $isTestBuild = Test-Path -LiteralPath $testMarker
        if ($isTestBuild -and -not $UpdateTestFeed) { throw 'publish\app is an UpdateTestFeed build (run without -SkipPublish)' }
        if ($UpdateTestFeed -and -not $isTestBuild) { throw 'publish\app is not an UpdateTestFeed build (run without -SkipPublish)' }
    }
    else {
        # Only the publish folders are emptied; other versions in dist stay
        foreach ($dir in $appDir, $agentDir, $agentSetupDir) {
            if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
        }
        if (Test-Path -LiteralPath $testMarker) { Remove-Item -LiteralPath $testMarker -Force }

        $testFeed = @()
        if ($UpdateTestFeed) {
            Write-Warning 'UpdateTestFeed: this MSI is for tests only. Do not release it.'
            $testFeed = @('-p:UpdateTestFeed=true')
        }
        Invoke-Checked 'Publishing the app (self-contained: users need no .NET runtime)' {
            dotnet publish "$repo\src\RemoteSwitcher.App\RemoteSwitcher.App.csproj" -c Release -r win-x64 --self-contained true '-p:PublishSingleFile=false' "-p:Version=$Version" @testFeed -o $appDir
        }
        if ($UpdateTestFeed) { [IO.File]::WriteAllText($testMarker, "UpdateTestFeed`n", [Text.Encoding]::ASCII) }
        Invoke-Checked 'Publishing the remote agent (self-contained single file)' {
            dotnet publish "$repo\src\RemoteSwitcher.Agent\RemoteSwitcher.Agent.csproj" -c Release -r win-x64 --self-contained true '-p:PublishSingleFile=true' '-p:IncludeNativeLibrariesForSelfExtract=true' '-p:DebugType=none' "-p:Version=$Version" -o $agentDir
        }

        $makensis = "${env:ProgramFiles(x86)}\NSIS\makensis.exe", "$env:ProgramFiles\NSIS\makensis.exe" |
            Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
        if (-not $makensis) { $makensis = (Get-Command makensis -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source }
        if (-not $makensis) { throw 'makensis not found. Install NSIS (https://nsis.sourceforge.io).' }

        # The agent installer only ships inside the app package, so it is built outside dist
        New-Item -ItemType Directory -Force -Path $agentSetupDir, "$appDir\agent" | Out-Null
        Invoke-Checked 'Compiling the agent installer' {
            & $makensis /V2 /INPUTCHARSET UTF8 "/DPRODUCT_VERSION=$number" '/DOUTPUT_DIR=..\publish\agent-setup' "$repo\installer\agent_installer.nsi"
        }
        Copy-Item -LiteralPath "$agentSetupDir\RemoteSwitcherAgent_v${number}_Setup.exe" -Destination $agentSetup -Force
    }

    foreach ($required in $appExe, $agentSetup) {
        if (-not (Test-Path -LiteralPath $required)) { throw "Missing $required (run without -SkipPublish)" }
    }
    $built = [Diagnostics.FileVersionInfo]::GetVersionInfo($appExe)
    $builtNumber = "$($built.FileMajorPart).$($built.FileMinorPart).$($built.FileBuildPart)"
    if ([version]$builtNumber -ne [version]$number) { throw "publish\app holds version $builtNumber, not $number (run without -SkipPublish)" }

    if (-not (Test-Path -LiteralPath $wix)) {
        Invoke-Checked 'Installing WiX 4.0.6 into installer\tools' { dotnet tool install wix --tool-path "$repo\installer\tools" --version 4.0.6 }
    }
    # "extension list" exits with a non-zero code when there is no extension yet, so only its text is checked
    if (-not ((& $wix extension list) -match '^WixToolset\.UI\.wixext 4\.0\.6')) {
        Invoke-Checked 'Adding the WiX UI extension' { & $wix extension add 'WixToolset.UI.wixext/4.0.6' }
    }

    Write-Host '[*] Harvesting the publish folder'
    & "$PSScriptRoot\harvest.ps1" -PublishDir $appDir -Output $fragment

    # A failed build must not leave an older package of the same version looking like its result
    foreach ($old in $msi, "$msi.sha256") {
        if (Test-Path -LiteralPath $old) { Remove-Item -LiteralPath $old -Force }
    }
    New-Item -ItemType Directory -Force -Path $distDir | Out-Null
    Invoke-Checked 'Building the MSI' {
        & $wix build -arch x64 -d "Version=$number" -d "PublishDir=$appDir" -ext WixToolset.UI.wixext -culture ko-KR `
            -pdb $wixpdb -intermediatefolder "$repo\installer\obj\wix" "$repo\installer\RemoteSwitcher.wxs" $fragment -o $msi
    }

    # "wix build" does not run the ICE checks, they are a separate step
    try {
        Invoke-Checked 'Validating the MSI (ICE)' { & $wix msi validate -pdb $wixpdb $msi }
    }
    catch {
        Remove-Item -LiteralPath $msi -Force
        throw
    }

    $stream = [IO.File]::OpenRead($msi)
    $sha256 = [Security.Cryptography.SHA256]::Create()
    try { $hash = [BitConverter]::ToString($sha256.ComputeHash($stream)).Replace('-', '').ToLowerInvariant() }
    finally { $sha256.Dispose(); $stream.Dispose() }
    [IO.File]::WriteAllText("$msi.sha256", "$hash  $([IO.Path]::GetFileName($msi))`n", [Text.Encoding]::ASCII)

    Write-Host "[OK] $msi"
    Write-Host "     sha256 $hash"
}
finally {
    Pop-Location
}
