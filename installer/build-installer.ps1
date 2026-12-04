# MCP by Inasoft - MCP server for Visual Components
# Copyright (C) 2026 Inasoft Systems GmbH
# SPDX-License-Identifier: AGPL-3.0-only
# Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

# Builds the setup of the Visual Components MCP server plugin:
#   1. builds the solution (Release, without copying into the local VC folder)
#   2. renders the icon and wizard images from the MCP logo
#   3. compiles installer\VcMcp.iss with Inno Setup 6.4+
#   4. signs plugin DLL, bridge, setup and uninstaller (signtool with the Authenticode certificate, e.g. the SafeNet
#      token; the token asks for its PIN) and verifies the signatures. A setup is always signed: without a valid
#      signature the build fails.
#   5. writes a .sha256 file next to the setup
# Output: installer\output\MCP_for_Visual_Components_by_Inasoft_Setup_<version>.exe
#
#   .\build-installer.ps1                 build and sign (default)
#   .\build-installer.ps1 -Unsigned       local test build only: MCP_for_Visual_Components_by_Inasoft_Setup_<version>_UNSIGNED.exe, never hand it out
#   .\build-installer.ps1 -SkipBuild      use the existing bin\Release files
#   .\build-installer.ps1 -Version 1.1.0  other version than the one in the file VERSION
param(
    [switch]$Unsigned,
    [switch]$Sign,          # obsolete: signing is the default
    [switch]$SkipBuild,
    [string]$Version = "",
    [string]$TimestampServer = "http://timestamp.digicert.com"
)
$ErrorActionPreference = "Stop"
$root = Resolve-Path (Join-Path $PSScriptRoot "..")
$iss = Join-Path $PSScriptRoot "VcMcp.iss"
$out = Join-Path $PSScriptRoot "output"

# version: three parts (major.minor.patch) as in SQL4automation; single source is the file VERSION in the repository
if (-not $Version) { $Version = (Get-Content (Join-Path $root "VERSION") -Raw).Trim() }
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Version '$Version' must have three parts, e.g. 1.0.0" }
foreach ($info in "src\VcMcp.Plugin\Properties\AssemblyInfo.cs", "src\VcMcp.Bridge\AssemblyInfo.cs") {
    $path = Join-Path $root $info
    $text = [IO.File]::ReadAllText($path)
    $new = $text -replace '(Assembly(File|Informational)?Version)\("[^"]*"\)', "`$1(`"$Version`")"
    if ($new -ne $text) { [IO.File]::WriteAllText($path, $new); Write-Host "Version $Version written to $info" }
}

function Find-Exe([string[]]$candidates, [string]$name) {
    foreach ($c in $candidates) { if ($c -and (Test-Path $c)) { return $c } }
    $cmd = Get-Command $name -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    return $null
}

# 1. build
if (-not $SkipBuild) {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    $msbuild = $null
    if (Test-Path $vswhere) {
        $msbuild = & $vswhere -latest -requires Microsoft.Component.MSBuild -find "MSBuild\**\Bin\MSBuild.exe" | Select-Object -First 1
    }
    if (-not $msbuild) { $msbuild = Find-Exe @() "MSBuild.exe" }
    if (-not $msbuild) { throw "MSBuild not found (install Visual Studio or the Build Tools)." }
    Write-Host "Building the solution with $msbuild"
    & $msbuild (Join-Path $root "McpForVisualComponents.sln") /p:Configuration=Release /p:Platform=x64 /p:DeployToVc=false /nologo /v:m
    if ($LASTEXITCODE -ne 0) { throw "Build failed." }
}
foreach ($f in "UX.VcMcp.dll", "VcMcpBridge.exe") {
    if (-not (Test-Path (Join-Path $root "bin\Release\$f"))) { throw "bin\Release\$f is missing; build first." }
}

# 2. assets
& (Join-Path $PSScriptRoot "make-assets.ps1") | Out-Host

# 3. Inno Setup
$iscc = Find-Exe @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
                   "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") "ISCC.exe"
if (-not $iscc) { throw "Inno Setup 6 (ISCC.exe) not found. Install it from https://jrsoftware.org/isdl.php" }
$suffix = if ($Unsigned) { "_UNSIGNED" } else { "" }
$isccArgs = @("/DAppVersion=$Version", "/DOutputDir=$out", "/DOutputSuffix=$suffix")

function Test-Signed([string]$file) {
    $s = Get-AuthenticodeSignature $file
    if ($s.Status -ne "Valid") { throw "Signature of $file is not valid: $($s.Status) $($s.StatusMessage)" }
    Write-Host "Signed: $(Split-Path $file -Leaf) ($($s.SignerCertificate.Subject))"
}

if (-not $Unsigned) {
    $signtool = Find-Exe @() "signtool.exe"
    if (-not $signtool) {
        $signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue |
            Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
    }
    if (-not $signtool) { throw "signtool.exe not found (Windows SDK)." }
    $signArgs = @("sign", "/a", "/fd", "sha256", "/tr", $TimestampServer, "/td", "sha256")
    # the plugin and the bridge themselves: Windows and virus scanners check them too
    $binaries = "UX.VcMcp.dll", "VcMcpBridge.exe" | ForEach-Object { Join-Path $root "bin\Release\$_" }
    Write-Host "Signing plugin and bridge (the token may ask for its PIN)"
    & $signtool @signArgs @binaries
    if ($LASTEXITCODE -ne 0) { throw "Signing plugin and bridge failed." }
    $binaries | ForEach-Object { Test-Signed $_ }
    # Inno Setup calls this command for setup and uninstaller; $f is the file to sign
    $isccArgs += "/DSignToolName=vcmcpsign"
    # $q is Inno's quote character: real quotes inside the argument are lost when Windows PowerShell 5.1 passes it on
    $isccArgs += "/Svcmcpsign=`$q$signtool`$q $($signArgs -join ' ') `$f"
} else {
    Write-Warning "UNSIGNED test build: only for this computer, never hand it out."
}
Write-Host "Compiling the setup (version $Version)"
& $iscc @isccArgs $iss
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed." }

# 5. checksum
$setup = Join-Path $out "MCP_for_Visual_Components_by_Inasoft_Setup_$Version$suffix.exe"
if (-not $Unsigned) { Test-Signed $setup }
$hash = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLower()
"$hash  $(Split-Path $setup -Leaf)" | Set-Content -Path "$setup.sha256" -Encoding ascii
Write-Host "Setup: $setup"
Write-Host "SHA256: $hash"
