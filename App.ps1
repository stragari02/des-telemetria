<#
.SYNOPSIS
  Compila (si hace falta) y abre la app visual des-telemetria (WinUI 3).
.EXAMPLE
  .\App.ps1            # abre como usuario estándar (solo controles de usuario)
  .\App.ps1 -Admin     # abre elevada (todos los controles)
  .\App.ps1 -Compilar  # fuerza recompilación
#>
param([switch]$Admin, [switch]$Compilar)
$proj = Join-Path $PSScriptRoot 'app\DesTelemetria.App\DesTelemetria.App.csproj'
$exe  = Join-Path $PSScriptRoot 'app\DesTelemetria.App\bin\x64\Release\net8.0-windows10.0.22621.0\win-x64\DesTelemetria.exe'

if ($Compilar -or -not (Test-Path $exe)) {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'Se necesita el .NET 8 SDK (dotnet) para compilar.' }
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'
    & dotnet build $proj -c Release -p:Platform=x64 -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'La compilación falló.' }
}
if ($Admin) { Start-Process $exe -Verb RunAs } else { Start-Process $exe }
