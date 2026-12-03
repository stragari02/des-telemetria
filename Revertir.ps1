<#
.SYNOPSIS
  Revierte los cambios de una ejecución de Aplicar.ps1 usando su respaldo.
.EXAMPLE
  .\Revertir.ps1                       # usa el respaldo más reciente
  .\Revertir.ps1 -Respaldo .\respaldos\respaldo-AAAAMMDD-HHMMSS.json
  .\Revertir.ps1 -Id OEM-03            # solo un control
#>
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High')]
param([string]$Respaldo, [string[]]$Id)
Import-Module (Join-Path $PSScriptRoot 'lib\DesTelemetria.psm1') -Force

if (-not $Respaldo) {
    $ult = Get-ChildItem (Join-Path $PSScriptRoot 'respaldos') -Filter 'respaldo-*.json' -ErrorAction SilentlyContinue |
        Sort-Object Name -Descending | Select-Object -First 1
    if (-not $ult) { 'No hay respaldos en .\respaldos'; return }
    $Respaldo = $ult.FullName
}
"Usando respaldo: $Respaldo"
$items = @(Get-Content $Respaldo -Raw -Encoding UTF8 | ConvertFrom-Json)
if ($Id) { $items = @($items | Where-Object { $_.Id -in $Id }) }

# Revertir en orden inverso
[array]::Reverse($items)
foreach ($b in $items) {
    if ($PSCmdlet.ShouldProcess($b.Id, 'Revertir')) {
        try { Invoke-RevertirControl -B $b; Write-Host "[OK]    $($b.Id) revertido" -ForegroundColor Green }
        catch { Write-Host "[FALLO] $($b.Id): $($_.Exception.Message)" -ForegroundColor Red }
    }
}
'Reinicia el equipo para completar la reversión.'
