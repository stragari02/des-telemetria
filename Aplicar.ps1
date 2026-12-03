<#
.SYNOPSIS
  Aplica las correcciones del catálogo, guardando antes un respaldo para poder revertir.
.DESCRIPTION
  -Nivel Recomendado : solo cambios seguros (por defecto).
  -Nivel Agresivo    : además los que pueden quitar funciones (ver columna Nota del informe).
  Los controles de nivel "Manual" nunca se aplican: se hacen a mano en cada app.
  Usa -WhatIf para ver qué haría sin cambiar nada.
  Los controles que requieren administrador se omiten si no se ejecuta elevado.
.EXAMPLE
  .\Aplicar.ps1 -WhatIf
  .\Aplicar.ps1
  .\Aplicar.ps1 -Nivel Agresivo
  .\Aplicar.ps1 -Id WIN-SVC-01,WIN-FW-01
#>
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High')]
param(
    [ValidateSet('Recomendado', 'Agresivo')][string]$Nivel = 'Recomendado',
    [string[]]$Id,
    [string]$Categoria,
    [switch]$SinPuntoRestauracion
)
Import-Module (Join-Path $PSScriptRoot 'lib\DesTelemetria.psm1') -Force
$admin = Test-EsAdmin

$niveles = @('Recomendado'); if ($Nivel -eq 'Agresivo') { $niveles += 'Agresivo' }
$controles = Get-Catalogo | Where-Object { $_.Tipo -ne 'Manual' -and $_.Nivel -in $niveles }
if ($Id)        { $controles = Get-Catalogo | Where-Object { $_.Id -in $Id -and $_.Tipo -ne 'Manual' -and $_.Nivel -ne 'Manual' } }
if ($Categoria) { $controles = $controles | Where-Object Categoria -like "*$Categoria*" }

# Solo lo que está expuesto
$pend = foreach ($c in $controles) { $e = Get-EstadoControl -C $c; if ($e.Estado -eq 'EXPUESTO') { $c } }
$pend = @($pend)
if ($pend.Count -eq 0) { 'Nada que aplicar: todo lo seleccionado ya está protegido.'; return }

$omitidos = @($pend | Where-Object { $_.Admin -and -not $admin })
if ($omitidos.Count) {
    Write-Host "Se omitirán $($omitidos.Count) controles que requieren administrador. Ejecuta PowerShell como administrador para aplicarlos todos." -ForegroundColor DarkYellow
    $pend = @($pend | Where-Object { -not ($_.Admin -and -not $admin) })
}
"Controles a aplicar ($Nivel): $($pend.Count)"

if (-not $WhatIfPreference -and $admin -and -not $SinPuntoRestauracion) {
    try {
        Checkpoint-Computer -Description 'des-telemetria: antes de aplicar' -RestorePointType MODIFY_SETTINGS -ErrorAction Stop
        'Punto de restauración del sistema creado.'
    } catch { Write-Host "No se pudo crear punto de restauración ($($_.Exception.Message)). Se continúa con el respaldo propio." -ForegroundColor DarkYellow }
}

$respaldo = @(); $errores = @()
foreach ($c in $pend) {
    if ($PSCmdlet.ShouldProcess("$($c.Id) $($c.Titulo)", 'Aplicar')) {
        try {
            $respaldo += Invoke-AplicarControl -C $c
            Write-Host "[OK]    $($c.Id) $($c.Titulo)" -ForegroundColor Green
        } catch {
            $errores += $c.Id
            Write-Host "[FALLO] $($c.Id) $($c.Titulo): $($_.Exception.Message)" -ForegroundColor Red
        }
    }
}

if ($respaldo.Count) {
    $dir = Join-Path $PSScriptRoot 'respaldos'
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory $dir | Out-Null }
    $f = Join-Path $dir ("respaldo-{0}.json" -f (Get-Date -Format 'yyyyMMdd-HHmmss'))
    $respaldo | ConvertTo-Json -Depth 6 | Out-File $f -Encoding utf8
    "`nRespaldo para revertir: $f"
    "Reinicia el equipo para que todos los cambios surtan efecto. Luego ejecuta .\Auditar.ps1 para verificar."
}
if ($errores.Count) { "Fallaron: $($errores -join ', ')" }
