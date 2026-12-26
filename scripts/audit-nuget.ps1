<#
.SYNOPSIS
    Restore the ZCode Avalonia solution with NuGet security warnings as errors
    and fail if any top-level or transitive vulnerable package is detected.

.EXAMPLE
    pwsh ./scripts/audit-nuget.ps1
    pwsh ./scripts/audit-nuget.ps1 -SkipRestore
#>
[CmdletBinding()]
param(
    [string]$SolutionPath = "",
    [switch]$SkipRestore
)

$ErrorActionPreference = "Stop"

if (-not $SolutionPath) {
    $repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
    $SolutionPath = Join-Path $repoRoot "zcode-avalonia" "ZCode.sln"
}

if (-not (Test-Path -LiteralPath $SolutionPath)) {
    throw "Solution file not found: $SolutionPath"
}

if (-not $SkipRestore) {
    Write-Host "[audit] Restoring $SolutionPath with NU1901..NU1904 as errors..."
    & dotnet restore $SolutionPath "/warnaserror:NU1901,NU1902,NU1903,NU1904"
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet restore failed with exit code $LASTEXITCODE"
    }
}

Write-Host "[audit] Running transitive NuGet vulnerability audit..."
$rawOutput = & dotnet list $SolutionPath package --vulnerable --include-transitive --format json
if ($LASTEXITCODE -ne 0) {
    throw "dotnet list package --vulnerable failed with exit code $LASTEXITCODE"
}

$jsonText = ($rawOutput -join "`n").Trim()
$jsonStart = $jsonText.IndexOf("{")
if ($jsonStart -lt 0) {
    throw "Unexpected output from dotnet list package --vulnerable (missing JSON payload)."
}
$report = $jsonText.Substring($jsonStart) | ConvertFrom-Json

$findings = New-Object System.Collections.Generic.List[string]
foreach ($proj in $report.projects) {
    if (-not $proj.PSObject.Properties["frameworks"]) { continue }
    foreach ($fw in $proj.frameworks) {
        foreach ($bucket in @("topLevelPackages", "transitivePackages")) {
            if (-not $fw.PSObject.Properties[$bucket]) { continue }
            foreach ($pkg in $fw.$bucket) {
                $advisories = @()
                if ($pkg.PSObject.Properties["vulnerabilities"]) {
                    foreach ($v in $pkg.vulnerabilities) {
                        $advisories += "$($v.severity) ($($v.advisoryurl))"
                    }
                }
                $detail = if ($advisories.Count -gt 0) { $advisories -join ", " } else { "vulnerable" }
                $findings.Add("$($proj.path) [$($fw.framework)/$bucket] $($pkg.id) $($pkg.resolvedVersion): $detail")
            }
        }
    }
}

if ($findings.Count -gt 0) {
    Write-Host "[audit] FAIL: $($findings.Count) vulnerable package reference(s) detected:" -ForegroundColor Red
    foreach ($line in $findings) {
        Write-Host "  - $line" -ForegroundColor Red
    }
    exit 1
}

$projectCount = if ($report.projects) { $report.projects.Count } else { 0 }
Write-Host "[audit] PASS: 0 vulnerable packages across $projectCount project(s)."
