<#
.SYNOPSIS
  Audits the telemetry of the system and of the apps. READ ONLY: it changes nothing.
.DESCRIPTION
  Evaluates every control of catalog.json and saves the report in .\reports\
  (readable audit-<date>.md + .json to compare).
  The language is the one chosen in the app (English by default); -Language overrides it.
.EXAMPLE
  .\Audit.ps1
  .\Audit.ps1 -Category 'Browsers'
  .\Audit.ps1 -Language es
#>
[CmdletBinding()]
param(
    [string]$Category,
    [string]$Folder,
    [string]$Language
)
if (-not $Folder) { $Folder = Join-Path $PSScriptRoot 'reports' }
Import-Module (Join-Path $PSScriptRoot 'lib\DesTelemetria.psm1') -Force
Initialize-DesTelemetria -Language $Language

$controls = Get-Catalog
if ($Category) { $controls = $controls | Where-Object { $_.Category -like "*$Category*" -or (T $_.Category) -like "*$Category*" } }

if (-not (Test-IsAdmin)) {
    Write-Host (T 'Note: without administrator privileges. Reading works the same; only Apply.ps1 needs elevation.') -ForegroundColor DarkYellow
}

$res = foreach ($c in $controls) { Get-ControlState -C $c }

$color = @{ 'OK' = 'Green'; 'EXPOSED' = 'Red'; 'REVIEW' = 'Yellow'; 'N/A' = 'DarkGray'; 'ERROR' = 'Magenta' }
foreach ($r in $res) {
    Write-Host ('{0,-10} {1,-9} {2,-6} {3}' -f $r.Id, (Get-StatusText $r.Status), (T $r.Severity), $r.Title) -ForegroundColor $color[$r.Status]
}
$md = Export-Report -Results $res -Folder $Folder
''
$res | Group-Object Status | ForEach-Object { '{0,-9} {1}' -f (Get-StatusText $_.Name), $_.Count }
"`n$(T 'Report: {0}' $md)"
