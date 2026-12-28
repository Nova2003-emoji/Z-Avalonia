<#
.SYNOPSIS
    Build Windows x64 Inno Setup installers and/or Portable ZIP archives (Full and/or Slim) for ZCode Avalonia.

.EXAMPLE
    .\scripts\package-windows.ps1
    .\scripts\package-windows.ps1 -Version 0.1.4 -PublishMode aot -Variants full,slim -Formats installer,portable
    .\scripts\package-windows.ps1 -SkipBuild -Variants full -Formats portable
#>
[CmdletBinding()]
param(
    [string]$Version = "",
    [ValidateSet("self-contained", "aot")]
    [string]$PublishMode = "self-contained",
    [string[]]$Variants = @("full", "slim"),
    [string[]]$Formats = @("installer", "portable"),
    [switch]$SkipBuild,
    [string]$PrebuiltAppDir = "",
    [string]$DepsCacheDir = "",
    [string]$OutputDir = ""
)

$ErrorActionPreference = "Stop"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$AvaloniaDir = Join-Path $RepoRoot "zcode-avalonia"
$PackagingDir = Join-Path $RepoRoot "packaging\windows"
$LockFile = Join-Path $PackagingDir "agent-lock.json"
$IssFile = Join-Path $PackagingDir "ZCode.iss"

if (-not $Version) {
    $propsPath = Join-Path $AvaloniaDir "Directory.Build.props"
    [xml]$propsXml = Get-Content -LiteralPath $propsPath
    $Version = ($propsXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
    if (-not $Version) { $Version = "0.1.0" }
}

if (-not $DepsCacheDir) { $DepsCacheDir = Join-Path $RepoRoot "dist\.deps-cache" }
if (-not $OutputDir) { $OutputDir = Join-Path $RepoRoot "dist\installers" }
$StagingRoot = Join-Path $RepoRoot "dist\.staging"

# Normalize comma-separated variants if passed as a single string
$NormalizedVariants = @()
foreach ($v in $Variants) {
    foreach ($part in ($v -split ",")) {
        $trimmed = $part.Trim().ToLowerInvariant()
        if ($trimmed -notin @("full", "slim")) {
            throw "Invalid variant '$trimmed'. Expected 'full' or 'slim'."
        }
        if ($NormalizedVariants -notcontains $trimmed) {
            $NormalizedVariants += $trimmed
        }
    }
}

# Normalize comma-separated formats if passed as a single string
$NormalizedFormats = @()
foreach ($f in $Formats) {
    foreach ($part in ($f -split ",")) {
        $trimmed = $part.Trim().ToLowerInvariant()
        if ($trimmed -notin @("installer", "portable")) {
            throw "Invalid format '$trimmed'. Expected 'installer' or 'portable'."
        }
        if ($NormalizedFormats -notcontains $trimmed) {
            $NormalizedFormats += $trimmed
        }
    }
}
if ($NormalizedFormats.Count -eq 0) {
    throw "At least one package format ('installer' or 'portable') is required."
}

$BuildInstaller = $NormalizedFormats -contains "installer"
$BuildPortable = $NormalizedFormats -contains "portable"

function Find-Iscc {
    $cmd = Get-Command iscc -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    foreach ($candidate in @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "${env:ProgramFiles}\Inno Setup 6\ISCC.exe",
        "${env:LOCALAPPDATA}\Programs\Inno Setup 6\ISCC.exe"
    )) {
        if ($candidate -and (Test-Path -LiteralPath $candidate)) {
            return $candidate
        }
    }
    throw "Inno Setup 6 (ISCC.exe) not found. Install Inno Setup 6 or add ISCC.exe to PATH."
}

function Ensure-BundledAgentZip {
    param([string]$CacheDir)

    if (-not (Test-Path -LiteralPath $LockFile)) {
        throw "Missing agent lockfile: $LockFile"
    }
    $lock = Get-Content -LiteralPath $LockFile -Raw | ConvertFrom-Json
    $sea = $lock.artifacts.seaWinX64
    if (-not $sea -or -not $sea.url -or -not $sea.sha256) {
        throw "Invalid agent-lock.json: missing artifacts.seaWinX64"
    }

    if (-not (Test-Path -LiteralPath $CacheDir)) {
        New-Item -ItemType Directory -Path $CacheDir -Force | Out-Null
    }
    $zipPath = Join-Path $CacheDir $sea.filename

    if (Test-Path -LiteralPath $zipPath) {
        $existingHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($existingHash -eq $sea.sha256.ToLowerInvariant()) {
            Write-Host "[deps] Reusing verified cached SEA archive: $zipPath"
            return $zipPath
        }
        Write-Warning "[deps] Cached file hash mismatch; re-downloading $($sea.filename)"
        Remove-Item -LiteralPath $zipPath -Force
    }

    Write-Host "[deps] Downloading $($sea.url) ..."
    $tmpPath = "$zipPath.download"
    Remove-Item -LiteralPath $tmpPath -Force -ErrorAction SilentlyContinue
    Invoke-WebRequest -Uri $sea.url -OutFile $tmpPath -UseBasicParsing
    $actualHash = (Get-FileHash -LiteralPath $tmpPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualHash -ne $sea.sha256.ToLowerInvariant()) {
        Remove-Item -LiteralPath $tmpPath -Force -ErrorAction SilentlyContinue
        throw "SHA256 mismatch for $($sea.filename): expected $($sea.sha256), got $actualHash"
    }
    Move-Item -LiteralPath $tmpPath -Destination $zipPath -Force
    Write-Host "[deps] Verified SHA256 OK: $actualHash"
    return $zipPath
}

$Iscc = if ($BuildInstaller) { Find-Iscc } else { "(skipped)" }
Write-Host "[pack] Version=$Version PublishMode=$PublishMode Variants=$($NormalizedVariants -join ',') Formats=$($NormalizedFormats -join ',') ISCC=$Iscc"

if (Test-Path -LiteralPath $StagingRoot) {
    Remove-Item -LiteralPath $StagingRoot -Recurse -Force
}
New-Item -ItemType Directory -Path $StagingRoot -Force | Out-Null
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

$BaseAppStage = Join-Path $StagingRoot "base-app"
New-Item -ItemType Directory -Path $BaseAppStage -Force | Out-Null

if ($SkipBuild) {
    $srcApp = if ($PrebuiltAppDir) { $PrebuiltAppDir } else { Join-Path $RepoRoot "dist\win-x64\app" }
    if (-not (Test-Path -LiteralPath (Join-Path $srcApp "ZCode.App.exe"))) {
        throw "Prebuilt ZCode.App.exe not found in $srcApp"
    }
    Write-Host "[pack] Copying prebuilt binaries from $srcApp"
    Copy-Item -Path (Join-Path $srcApp "*") -Destination $BaseAppStage -Recurse -Force
} else {
    Write-Host "[build] Publishing ZCode.App ($PublishMode)..."
    $appProj = Join-Path $AvaloniaDir "src\ZCode.App\ZCode.App.csproj"
    $publishArgs = @(
        "publish", $appProj,
        "-c", "Release",
        "-r", "win-x64",
        "-p:Version=$Version",
        "-p:DebugSymbols=false",
        "-p:DebugType=None",
        # Packaged releases never ship dev/E2E/perf/snapshot harnesses, mock/replay transports or
        # the E2E auto-approve hook (see ZCode.App.csproj); ordinary dev builds keep them.
        "-p:ZCodeIncludeDevHarnesses=false",
        "-o", $BaseAppStage
    )
    if ($PublishMode -eq "aot") {
        $publishArgs += @("-p:PublishAot=true", "-p:StripSymbols=true")
    } else {
        $publishArgs += @("--self-contained", "true", "-p:PublishAot=false")
    }

    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }
}

# Remove PDB debug symbols and any stale agent directory from base staging
Get-ChildItem -Path $BaseAppStage -Filter "*.pdb" -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force
$staleAgent = Join-Path $BaseAppStage "agent"
if (Test-Path -LiteralPath $staleAgent) {
    Remove-Item -LiteralPath $staleAgent -Recurse -Force
}

# Include repository license & notice in every installer
Copy-Item -LiteralPath (Join-Path $RepoRoot "LICENSE") -Destination (Join-Path $BaseAppStage "LICENSE") -Force
Copy-Item -LiteralPath (Join-Path $RepoRoot "NOTICE") -Destination (Join-Path $BaseAppStage "NOTICE") -Force

$SeaZipPath = $null
if ($NormalizedVariants -contains "full") {
    $SeaZipPath = Ensure-BundledAgentZip -CacheDir $DepsCacheDir
}

$Produced = @()

foreach ($variant in $NormalizedVariants) {
    $variantStage = Join-Path $StagingRoot $variant
    New-Item -ItemType Directory -Path $variantStage -Force | Out-Null
    Copy-Item -Path (Join-Path $BaseAppStage "*") -Destination $variantStage -Recurse -Force

    if ($variant -eq "full") {
        Write-Host "[pack] Extracting SEA agent into full staging..."
        $seaExtract = Join-Path $StagingRoot "sea-extract"
        if (Test-Path -LiteralPath $seaExtract) { Remove-Item -LiteralPath $seaExtract -Recurse -Force }
        Expand-Archive -LiteralPath $SeaZipPath -DestinationPath $seaExtract -Force
        $agentSrc = Join-Path $seaExtract "agent"
        if (-not (Test-Path -LiteralPath (Join-Path $agentSrc "zcode-agent.exe"))) {
            throw "Extracted SEA archive missing agent/zcode-agent.exe"
        }
        Copy-Item -LiteralPath $agentSrc -Destination (Join-Path $variantStage "agent") -Recurse -Force
    }

    if ($BuildInstaller) {
        Write-Host "[pack] Compiling Inno Setup installer ($variant)..."
        & $Iscc `
            "/DAppVersion=$Version" `
            "/DVariant=$variant" `
            "/DSourceDir=$variantStage" `
            "/DOutputDir=$OutputDir" `
            "/DRepoRoot=$RepoRoot" `
            $IssFile
        if ($LASTEXITCODE -ne 0) {
            throw "ISCC failed for variant '$variant' with exit code $LASTEXITCODE"
        }

        $exeName = "ZCode-Avalonia-$Version-win-x64-$variant-setup.exe"
        $exePath = Join-Path $OutputDir $exeName
        if (-not (Test-Path -LiteralPath $exePath)) {
            throw "Expected installer not produced: $exePath"
        }
        $Produced += $exePath
    }

    if ($BuildPortable) {
        Write-Host "[pack] Creating portable ZIP archive ($variant)..."
        $portableRootName = "ZCode-Avalonia-$Version-win-x64-$variant-portable"
        $portableContainer = Join-Path $StagingRoot "portable-$variant"
        $portableDir = Join-Path $portableContainer $portableRootName
        if (Test-Path -LiteralPath $portableContainer) {
            Remove-Item -LiteralPath $portableContainer -Recurse -Force
        }
        New-Item -ItemType Directory -Path $portableDir -Force | Out-Null
        Copy-Item -Path (Join-Path $variantStage "*") -Destination $portableDir -Recurse -Force

        $flagContent = @(
            "ZCode Avalonia Portable Mode Marker"
            "Keep this file next to ZCode.App.exe to store all settings, sessions, SQLite DB, plugins, and state under .\data\."
            "Delete this file to use the standard user profile (~/.zcode)."
        ) -join "`r`n"
        Set-Content -LiteralPath (Join-Path $portableDir "portable.flag") -Value $flagContent -Encoding UTF8
        New-Item -ItemType Directory -Path (Join-Path $portableDir "data") -Force | Out-Null

        $zipName = "$portableRootName.zip"
        $zipPath = Join-Path $OutputDir $zipName
        if (Test-Path -LiteralPath $zipPath) {
            Remove-Item -LiteralPath $zipPath -Force
        }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [System.IO.Compression.ZipFile]::CreateFromDirectory(
            $portableContainer,
            $zipPath,
            [System.IO.Compression.CompressionLevel]::Optimal,
            $false)
        if (-not (Test-Path -LiteralPath $zipPath)) {
            throw "Expected portable ZIP not produced: $zipPath"
        }
        $Produced += $zipPath
    }
}

# Generate SHA256SUMS.txt
$sumsPath = Join-Path $OutputDir "SHA256SUMS.txt"
$sumLines = @()
foreach ($file in $Produced) {
    $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
    $name = Split-Path -Leaf $file
    $sizeMb = [math]::Round((Get-Item -LiteralPath $file).Length / 1MB, 2)
    $sumLines += "$hash  $name"
    Write-Host "[done] $name ($sizeMb MB)  sha256=$hash"
}
Set-Content -LiteralPath $sumsPath -Value ($sumLines -join "`n") -Encoding ASCII

Remove-Item -LiteralPath $StagingRoot -Recurse -Force -ErrorAction SilentlyContinue
Write-Host "[done] Checksums written to $sumsPath"
