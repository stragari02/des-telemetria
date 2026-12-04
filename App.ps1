<#
.SYNOPSIS
  Builds (if needed) and opens the des-telemetria visual app (WinUI 3).
.EXAMPLE
  .\App.ps1           # opens as a standard user (user controls only)
  .\App.ps1 -Admin    # opens elevated (every control)
  .\App.ps1 -Build    # forces a rebuild
#>
param([switch]$Admin, [switch]$Build)
$proj = Join-Path $PSScriptRoot 'app\DesTelemetria.App\DesTelemetria.App.csproj'
$exe  = Join-Path $PSScriptRoot 'app\DesTelemetria.App\bin\x64\Release\net8.0-windows10.0.22621.0\win-x64\DesTelemetria.exe'

if ($Build -or -not (Test-Path $exe)) {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'The .NET 8 SDK (dotnet) is needed to build.' }
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'
    & dotnet build $proj -c Release -p:Platform=x64 -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'The build failed.' }
}
if ($Admin) { Start-Process $exe -Verb RunAs } else { Start-Process $exe }
