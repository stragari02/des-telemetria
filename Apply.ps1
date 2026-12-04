<#
.SYNOPSIS
  Applies the catalog fixes, saving a backup first so they can be reverted.
.DESCRIPTION
  -Level Recommended : only safe changes (default).
  -Level Aggressive  : also the ones that may remove features (see the Note column of the report).
  Controls with level "Manual" are never applied: they are done by hand in each app.
  Use -WhatIf to see what it would do without changing anything.
  Controls that require administrator are skipped if it is not run elevated.
  The language is the one chosen in the app (English by default); -Language overrides it.
.EXAMPLE
  .\Apply.ps1 -WhatIf
  .\Apply.ps1
  .\Apply.ps1 -Level Aggressive
  .\Apply.ps1 -Id WIN-SVC-01,WIN-FW-01
#>
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High')]
param(
    [ValidateSet('Recommended', 'Aggressive')][string]$Level = 'Recommended',
    [string[]]$Id,
    [string]$Category,
    [switch]$NoRestorePoint,
    [string]$Language
)
Import-Module (Join-Path $PSScriptRoot 'lib\DesTelemetria.psm1') -Force
Initialize-DesTelemetria -Language $Language
$admin = Test-IsAdmin

$levels = @('Recommended'); if ($Level -eq 'Aggressive') { $levels += 'Aggressive' }
$controls = Get-Catalog | Where-Object { $_.Type -ne 'Manual' -and $_.Level -in $levels }
if ($Id)       { $controls = Get-Catalog | Where-Object { $_.Id -in $Id -and $_.Type -ne 'Manual' -and $_.Level -ne 'Manual' } }
if ($Category) { $controls = $controls | Where-Object { $_.Category -like "*$Category*" -or (T $_.Category) -like "*$Category*" } }

# Only what is exposed
$pend = foreach ($c in $controls) { $e = Get-ControlState -C $c; if ($e.Status -eq 'EXPOSED') { $c } }
$pend = @($pend)
if ($pend.Count -eq 0) { T 'Nothing to apply: everything selected is already protected.'; return }

$skipped = @($pend | Where-Object { $_.Admin -and -not $admin })
if ($skipped.Count) {
    Write-Host (T '{0} controls that require administrator will be skipped. Run PowerShell as administrator to apply them all.' $skipped.Count) -ForegroundColor DarkYellow
    $pend = @($pend | Where-Object { -not ($_.Admin -and -not $admin) })
}
T 'Controls to apply ({0}): {1}' (T $Level) $pend.Count

if (-not $WhatIfPreference -and $admin -and -not $NoRestorePoint) {
    try {
        Checkpoint-Computer -Description 'des-telemetria: before applying' -RestorePointType MODIFY_SETTINGS -ErrorAction Stop
        T 'System restore point created.'
    } catch { Write-Host (T 'Could not create a restore point ({0}). Continuing with our own backup.' $_.Exception.Message) -ForegroundColor DarkYellow }
}

$backup = @(); $errors = @()
foreach ($c in $pend) {
    if ($PSCmdlet.ShouldProcess("$($c.Id) $($c.Title)", (T 'Apply'))) {
        try {
            $backup += Invoke-ApplyControl -C $c
            Write-Host "[OK]    $($c.Id) $($c.Title)" -ForegroundColor Green
        } catch {
            $errors += $c.Id
            Write-Host "[$(T 'FAILED')] $($c.Id) $($c.Title): $($_.Exception.Message)" -ForegroundColor Red
        }
    }
}

if ($backup.Count) {
    $dir = Join-Path $PSScriptRoot 'backups'
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory $dir | Out-Null }
    $f = Join-Path $dir ("backup-{0}.json" -f (Get-Date -Format 'yyyyMMdd-HHmmss'))
    ConvertTo-Json -InputObject $backup -Depth 6 | Out-File $f -Encoding utf8
    "`n$(T 'Backup to revert: {0}' $f)"
    T 'Restart the computer so every change takes effect. Then run .\Audit.ps1 to verify.'
}
if ($errors.Count) { T 'Failed: {0}' ($errors -join ', ') }
