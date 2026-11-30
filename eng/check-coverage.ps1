#Requires -Version 5.1
<#
.SYNOPSIS
    Merges all Cobertura reports produced by `dotnet test --collect:"XPlat Code Coverage"`
    and enforces a minimum line/branch coverage per shipped assembly.

.DESCRIPTION
    `dotnet test` collects coverage separately for every test project, so a threshold in
    coverlet.runsettings would be evaluated once per run against whatever subset of assemblies
    that project happens to load. This script instead merges every report into a single view of
    each assembly and applies one threshold per assembly.

    It fails when an expected assembly is missing (so a broken collector cannot silently pass)
    and when any assembly falls below its configured minimum.

.PARAMETER ResultsDirectory
    Directory containing the per-project TestResults folders with coverage.cobertura.xml files.

.EXAMPLE
    dotnet test --collect:"XPlat Code Coverage" --results-directory artifacts/coverage
    pwsh ./eng/check-coverage.ps1 -ResultsDirectory artifacts/coverage
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $ResultsDirectory
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Minimum coverage, in percent. Raise these as coverage improves; never lower them to make a build
# pass. Each entry must have a matching report, otherwise the gate fails (guards against a test
# project silently dropping the collector, as happened before).
#
# Current measured baselines (2026-11-30): SimpleMediator 81.1% / 71.8%, Outbox 65.2% / 54.5%,
# SourceGenerator 83.1% / 69.0%. The thresholds sit ~2 points below so concurrent tests cannot make
# the gate flaky; the Outbox package is the lowest and the next candidate for new tests.
$thresholds = @(
    [pscustomobject]@{ Assembly = 'SimpleMediator';                    Line = 80.0; Branch = 70.0 }
    [pscustomobject]@{ Assembly = 'SimpleMediator.Outbox';             Line = 63.0; Branch = 52.0 }
    [pscustomobject]@{ Assembly = 'SimpleMediator.SourceGenerator';    Line = 81.0; Branch = 67.0 }
)

if (-not (Test-Path -LiteralPath $ResultsDirectory)) {
    Write-Error "Coverage results directory not found: $ResultsDirectory"
}

$reports = Get-ChildItem -LiteralPath $ResultsDirectory -Recurse -Filter 'coverage.cobertura.xml' -File
if ($reports.Count -eq 0) {
    Write-Error "No coverage.cobertura.xml found under '$ResultsDirectory'. Did the coverlet.collector package get registered for every test project?"
}

# key = "assembly|file|line" -> hits / branch counters, merged across every report.
$lineHits = @{}
$branchCounts = @{}

foreach ($report in $reports) {
    $xml = [xml](Get-Content -LiteralPath $report.FullName -Raw)

    foreach ($package in $xml.coverage.packages.package) {
        $assembly = $package.GetAttribute('name')
        foreach ($class in $package.classes.class) {
            $file = $class.GetAttribute('filename')
            foreach ($line in $class.lines.line) {
                $number = $line.GetAttribute('number')
                if ([string]::IsNullOrEmpty($number)) { continue }

                $key = '{0}|{1}|{2}' -f $assembly, $file, $number

                $hits = 0
                [void][int]::TryParse($line.GetAttribute('hits'), [ref]$hits)
                if ($lineHits.ContainsKey($key)) {
                    if ($hits -gt $lineHits[$key]) { $lineHits[$key] = $hits }
                }
                else {
                    $lineHits[$key] = $hits
                }

                $conditionCoverage = $line.GetAttribute('condition-coverage')
                if ($conditionCoverage -match '\((\d+)/(\d+)\)') {
                    $covered = [int]$Matches[1]
                    $total = [int]$Matches[2]
                    if ($branchCounts.ContainsKey($key)) {
                        # Same branch point across reports: keep the best covered count.
                        if ($covered -gt $branchCounts[$key].Covered) {
                            $branchCounts[$key] = [pscustomobject]@{ Covered = $covered; Total = $total }
                        }
                    }
                    else {
                        $branchCounts[$key] = [pscustomobject]@{ Covered = $covered; Total = $total }
                    }
                }
            }
        }
    }
}

$stats = @{}
foreach ($key in $lineHits.Keys) {
    $assembly = $key.Split('|')[0]
    if (-not $stats.ContainsKey($assembly)) {
        $stats[$assembly] = [pscustomobject]@{ LinesTotal = 0; LinesCovered = 0; BranchesTotal = 0; BranchesCovered = 0 }
    }

    $stats[$assembly].LinesTotal++
    if ($lineHits[$key] -gt 0) { $stats[$assembly].LinesCovered++ }
}

foreach ($key in $branchCounts.Keys) {
    $assembly = $key.Split('|')[0]
    if (-not $stats.ContainsKey($assembly)) { continue }
    $stats[$assembly].BranchesTotal += $branchCounts[$key].Total
    $stats[$assembly].BranchesCovered += $branchCounts[$key].Covered
}

function Get-Rate([int] $covered, [int] $total) {
    if ($total -le 0) { return 100.0 }
    return 100.0 * $covered / $total
}

$failures = [System.Collections.Generic.List[string]]::new()

Write-Host ''
Write-Host ('{0,-34} {1,-22} {2,-22}' -f 'Assembly', 'Lines', 'Branches') -ForegroundColor Cyan
Write-Host ('{0,-34} {1,-22} {2,-22}' -f ('-' * 34), ('-' * 22), ('-' * 22))

foreach ($threshold in $thresholds) {
    $assembly = $threshold.Assembly
    if (-not $stats.ContainsKey($assembly)) {
        Write-Host ('{0,-34} {1}' -f $assembly, 'MISSING REPORT') -ForegroundColor Red
        $failures.Add("No coverage was collected for assembly '$assembly'.")
        continue
    }

    $stat = $stats[$assembly]
    $lineRate = Get-Rate $stat.LinesCovered $stat.LinesTotal
    $branchRate = Get-Rate $stat.BranchesCovered $stat.BranchesTotal

    $lineText = '{0,6}/{1,-6} {2,6:N1}% (>= {3:N1}%)' -f $stat.LinesCovered, $stat.LinesTotal, $lineRate, $threshold.Line
    $branchText = '{0,6}/{1,-6} {2,6:N1}% (>= {3:N1}%)' -f $stat.BranchesCovered, $stat.BranchesTotal, $branchRate, $threshold.Branch

    if ($lineRate -lt $threshold.Line -or $branchRate -lt $threshold.Branch) {
        Write-Host ('{0,-34} {1,-22} {2,-22}' -f $assembly, $lineText, $branchText) -ForegroundColor Red
        if ($lineRate -lt $threshold.Line) {
            $failures.Add(("'{0}' line coverage {1:N1}% is below the {2:N1}% minimum." -f $assembly, $lineRate, $threshold.Line))
        }

        if ($branchRate -lt $threshold.Branch) {
            $failures.Add(("'{0}' branch coverage {1:N1}% is below the {2:N1}% minimum." -f $assembly, $branchRate, $threshold.Branch))
        }
    }
    else {
        Write-Host ('{0,-34} {1,-22} {2,-22}' -f $assembly, $lineText, $branchText) -ForegroundColor Green
    }
}

Write-Host ''
if ($failures.Count -gt 0) {
    foreach ($failure in $failures) {
        # Surfaces as an error annotation in GitHub Actions.
        Write-Host "::error::$failure"
        Write-Host "ERROR: $failure" -ForegroundColor Red
    }

    exit 1
}

Write-Host 'Coverage thresholds satisfied.' -ForegroundColor Green
