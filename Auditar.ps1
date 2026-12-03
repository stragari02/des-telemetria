<#
.SYNOPSIS
  Audita la telemetría del sistema y de las apps. SOLO LECTURA: no cambia nada.
.DESCRIPTION
  Evalúa cada control de catalogo.psd1 y guarda el informe en .\reportes\
  (auditoria-<fecha>.md legible + .json para comparar).
.EXAMPLE
  .\Auditar.ps1
  .\Auditar.ps1 -Categoria 'Navegadores'
#>
[CmdletBinding()]
param(
    [string]$Categoria,
    [string]$Carpeta
)
if (-not $Carpeta) { $Carpeta = Join-Path $PSScriptRoot 'reportes' }
Import-Module (Join-Path $PSScriptRoot 'lib\DesTelemetria.psm1') -Force

$controles = Get-Catalogo
if ($Categoria) { $controles = $controles | Where-Object Categoria -like "*$Categoria*" }

if (-not (Test-EsAdmin)) {
    Write-Host 'Aviso: sin privilegios de administrador. La lectura funciona igual; solo Aplicar.ps1 necesita elevación.' -ForegroundColor DarkYellow
}

$res = foreach ($c in $controles) { Get-EstadoControl -C $c }

$color = @{ 'OK' = 'Green'; 'EXPUESTO' = 'Red'; 'REVISAR' = 'Yellow'; 'N/A' = 'DarkGray'; 'ERROR' = 'Magenta' }
foreach ($r in $res) {
    Write-Host ('{0,-10} {1,-9} {2,-6} {3}' -f $r.Id, $r.Estado, $r.Severidad, $r.Titulo) -ForegroundColor $color[$r.Estado]
}
$md = Export-Informe -Resultados $res -Carpeta $Carpeta
''
$res | Group-Object Estado | ForEach-Object { '{0,-9} {1}' -f $_.Name, $_.Count }
"`nInforme: $md"
