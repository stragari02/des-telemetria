<#
.SYNOPSIS
  Reverts the changes of an Apply.ps1 run using its backup.
.DESCRIPTION
  Backups of the Spanish version (respaldo-*.json, also the ones kept in legacy\) are read too.
  The language is the one chosen in the app (English by default); -Language overrides it.
.EXAMPLE
  .\Revert.ps1                       # uses the most recent backup
  .\Revert.ps1 -Backup .\backups\backup-YYYYMMDD-HHMMSS.json
  .\Revert.ps1 -Id OEM-03            # only one control
#>
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High')]
param([string]$Backup, [string[]]$Id, [string]$Language)
Import-Module (Join-Path $PSScriptRoot 'lib\DesTelemetria.psm1') -Force
Initialize-DesTelemetria -Language $Language

if (-not $Backup) {
    $last = Get-ChildItem (Join-Path $PSScriptRoot 'backups') -Filter 'backup-*.json' -ErrorAction SilentlyContinue |
        Sort-Object Name -Descending | Select-Object -First 1
    if (-not $last) { T 'There are no backups in .\backups'; return }
    $Backup = $last.FullName
}
T 'Using backup: {0}' $Backup
# Windows PowerShell returns a JSON array as one object: unroll it into its records.
$raw = ConvertFrom-LegacyRecord -Node (Get-Content -LiteralPath $Backup -Raw -Encoding UTF8 | ConvertFrom-Json)
$items = @($raw | ForEach-Object { $_ })
if ($Id) { $items = @($items | Where-Object { $_.Id -in $Id }) }

# Revert in reverse order
[array]::Reverse($items)
foreach ($b in $items) {
    if ($PSCmdlet.ShouldProcess($b.Id, (T 'Revert'))) {
        try { Invoke-RevertControl -B $b; Write-Host "[OK]    $(T '{0} reverted' $b.Id)" -ForegroundColor Green }
        catch { Write-Host "[$(T 'FAILED')] $($b.Id): $($_.Exception.Message)" -ForegroundColor Red }
    }
}
T 'Restart the computer to complete the revert.'
