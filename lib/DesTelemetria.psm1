# Motor común de des-telemetria. Compatible con Windows PowerShell 5.1.

$script:Raiz = Split-Path -Parent $PSScriptRoot

function Test-EsAdmin {
    $p = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    return $p.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

# ------------------------------------------------------------------ catálogo dinámico (reglas)
# Una regla añade sus controles solo si su software está en ESTE equipo (programas instalados,
# servicios, rutas o comandos en el PATH). Mismo comportamiento que Core/Reglas.cs de la app.
function Get-EquipoReglas {
    $prog = New-Object System.Collections.Generic.List[string]
    foreach ($k in 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*',
                   'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*',
                   'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*') {
        foreach ($p in @(Get-ItemProperty -Path $k -ErrorAction SilentlyContinue)) {
            $n = $null; if ($p.PSObject.Properties['DisplayName']) { $n = [string]$p.DisplayName }
            if ($n -and $n.Trim()) {
                $e = ''; if ($p.PSObject.Properties['Publisher']) { $e = [string]$p.Publisher }
                $prog.Add(('{0} | {1}' -f $n.Trim(), $e))
            }
        }
    }
    $serv = New-Object System.Collections.Generic.List[string]
    foreach ($s in @(Get-Service -ErrorAction SilentlyContinue)) { $serv.Add($s.Name); $serv.Add($s.DisplayName) }
    return @{ Programas = $prog; Servicios = $serv }
}

function Test-ReglaDetectada($D, $Equipo) {
    if (-not $D) { return $false }
    $pp = Get-Val $D 'Programas'; $ps = Get-Val $D 'Servicios'
    if ($pp) { foreach ($x in $Equipo.Programas) { if ($x -match $pp) { return $true } } }
    if ($ps) { foreach ($x in $Equipo.Servicios) { if ($x -match $ps) { return $true } } }
    foreach ($r in @(Get-Val $D 'Rutas')) {
        if ($r -and (Test-Path -LiteralPath ([Environment]::ExpandEnvironmentVariables($r)))) { return $true }
    }
    foreach ($c in @(Get-Val $D 'Comandos')) {
        if ($c -and (Get-Command $c -CommandType Application -ErrorAction SilentlyContinue)) { return $true }
    }
    return $false
}

function Expand-Reglas($Reglas) {
    $Reglas = @($Reglas | Where-Object { $_ })
    if (-not $Reglas.Count) { return @() }
    $equipo = Get-EquipoReglas
    foreach ($r in $Reglas) {
        if (Test-ReglaDetectada (Get-Val $r 'Detectar') $equipo) { @($r.Controles) }
    }
}

function Get-Catalogo {
    # Catálogo fijo + reglas cuyo software está en este equipo + lo detectado por el último escaneo
    # de la app (escaneo\detectados.json), si existe.
    param([string]$Ruta = (Join-Path $script:Raiz 'catalogo.json'), [switch]$SinEscaneo)
    $cat = Get-Content -LiteralPath $Ruta -Raw -Encoding UTF8 | ConvertFrom-Json
    $controles = @($cat.Controles)
    $ids = @{}; foreach ($c in $controles) { $ids[$c.Id] = $true }
    foreach ($c in @(Expand-Reglas (Get-Val $cat 'Reglas'))) {
        if (-not $ids.ContainsKey($c.Id)) { $ids[$c.Id] = $true; $controles += $c }
    }
    $det = Join-Path $script:Raiz 'escaneo\detectados.json'
    if (-not $SinEscaneo -and (Test-Path -LiteralPath $det)) {
        $controles += @((Get-Content -LiteralPath $det -Raw -Encoding UTF8 | ConvertFrom-Json).Controles)
    }
    foreach ($c in $controles) {
        $props = $c.PSObject.Properties.Name
        if ($props -notcontains 'Admin') {
            $req = $false
            switch ($c.Tipo) {
                'Reg'      { $req = $c.Path -like 'HKLM:*' }
                'Inicio'   { $req = $c.Path -like 'HKLM:*' }
                'Servicio' { $req = $true }
                'Tarea'    { $req = $true }
                'Firewall' { $req = $true }
                'FirewallPrograma' { $req = $true }
                'EventLog' { $req = $true }
            }
            $c | Add-Member -NotePropertyName Admin -NotePropertyValue $req
        }
        if ($props -notcontains 'Nota') { $c | Add-Member -NotePropertyName Nota -NotePropertyValue '' }
        $c
    }
}

function Get-Val($obj, [string]$prop) {
    if ($obj.PSObject.Properties.Name -contains $prop) { return $obj.$prop }
    return $null
}

# ------------------------------------------------------------------ lectura de estado
function Get-RegActual([string]$Path, [string]$Name) {
    if (-not (Test-Path -LiteralPath $Path)) { return @{ Existe = $false; Valor = $null; Tipo = $null } }
    $k = Get-Item -LiteralPath $Path
    if ($k.GetValueNames() -notcontains $Name) { return @{ Existe = $false; Valor = $null; Tipo = $null } }
    return @{ Existe = $true; Valor = $k.GetValue($Name); Tipo = $k.GetValueKind($Name).ToString() }
}

function Get-TareasCoincidentes([string]$Patron) {
    Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object { ($_.TaskPath + $_.TaskName) -like $Patron }
}

function Expand-Ruta([string]$r) { [Environment]::ExpandEnvironmentVariables($r) }

function Get-EstadoControl {
    param([Parameter(Mandatory)]$C)
    $estado = 'ERROR'; $actual = ''; $esperado = ''
    try {
        $req = Get-Val $C 'RequiereRuta'
        if ($req -and -not (Test-Path -LiteralPath $req)) {
            return New-Resultado $C 'N/A' 'App no instalada' ''
        }
        switch ($C.Tipo) {
            'Reg' {
                $esperado = [string]$C.Valor
                $r = Get-RegActual $C.Path $C.Name
                if (-not $r.Existe) { $actual = '<no definido>' } else { $actual = [string]$r.Valor }
                if ($r.Existe -and ([string]$r.Valor -eq [string]$C.Valor)) { $estado = 'OK' } else { $estado = 'EXPUESTO' }
            }
            'Servicio' {
                $esperado = $C.Inicio
                $s = Get-Service -Name $C.Servicio -ErrorAction SilentlyContinue
                if (-not $s) { return New-Resultado $C 'N/A' 'Servicio no existe' $esperado }
                $actual = "$($s.StartType) / $($s.Status)"
                if ($s.StartType.ToString() -eq $C.Inicio) { $estado = 'OK' } else { $estado = 'EXPUESTO' }
            }
            'Tarea' {
                $esperado = 'Disabled'
                $t = @(Get-TareasCoincidentes $C.Tarea)
                if ($t.Count -eq 0) { return New-Resultado $C 'N/A' 'Tarea no existe' $esperado }
                $act = @($t | Where-Object { $_.State -ne 'Disabled' })
                $actual = "$($act.Count) de $($t.Count) activas"
                if ($act.Count -eq 0) { $estado = 'OK' } else { $estado = 'EXPUESTO' }
            }
            'Env' {
                $esperado = $C.Valor
                $v = [Environment]::GetEnvironmentVariable($C.Variable, 'User')
                if (-not $v) { $v = [Environment]::GetEnvironmentVariable($C.Variable, 'Machine') }
                if ($v) { $actual = $v } else { $actual = '<no definido>' }
                if ($v -eq $C.Valor) { $estado = 'OK' } else { $estado = 'EXPUESTO' }
            }
            'Inicio' {
                $esperado = 'Deshabilitado en el inicio'
                $r = Get-RegActual $C.Path $C.Name
                $deshab = $r.Existe -and ($r.Valor -is [byte[]]) -and $r.Valor.Length -gt 0 -and (($r.Valor[0] -band 1) -eq 1)
                if ($deshab) { $actual = $esperado; $estado = 'OK' } else { $actual = 'Arranca con Windows'; $estado = 'EXPUESTO' }
            }
            { $_ -in 'Firewall', 'FirewallPrograma' } {
                $esperado = 'Regla de bloqueo activa'
                $r = @(Get-NetFirewallRule -DisplayName $C.Regla -ErrorAction SilentlyContinue | Where-Object Enabled -eq 'True')
                if ($r.Count -gt 0) { $actual = 'Existe'; $estado = 'OK' } else { $actual = 'No existe'; $estado = 'EXPUESTO' }
            }
            'EventLog' {
                $esperado = 'Deshabilitado'
                $l = Get-WinEvent -ListLog $C.Log -ErrorAction SilentlyContinue
                if (-not $l) { return New-Resultado $C 'N/A' 'Registro no existe' $esperado }
                if ($l.IsEnabled) { $actual = "Habilitado ($($l.RecordCount) eventos)"; $estado = 'EXPUESTO' } else { $actual = 'Deshabilitado'; $estado = 'OK' }
            }
            'Texto' {
                $esperado = $C.Valor
                $f = Expand-Ruta $C.Archivo
                if (-not (Test-Path -LiteralPath $f)) { return New-Resultado $C 'N/A' 'Archivo no existe' $esperado }
                $txt = [IO.File]::ReadAllText($f)
                $m = [regex]::Match($txt, '"' + [regex]::Escape($C.Clave) + '"\s*:\s*([^,\r\n}]+)')
                if ($m.Success) { $actual = $m.Groups[1].Value.Trim() } else { $actual = '<no definido>' }
                if ($m.Success -and $actual -eq $C.Valor) { $estado = 'OK' } else { $estado = 'EXPUESTO' }
            }
            'Manual' { $estado = 'REVISAR'; $actual = '-'; $esperado = '-' }
        }
        if ($C.Nivel -eq 'Manual' -and $estado -eq 'EXPUESTO') { $estado = 'REVISAR' }
    } catch {
        $actual = "Error: $($_.Exception.Message)"
    }
    return New-Resultado $C $estado $actual $esperado
}

function Get-AccionTexto($C) {
    switch ($C.Tipo) {
        'Reg'      { return "Registro: $($C.Path)\$($C.Name) = $($C.Valor) ($($C.TipoValor))" }
        'Servicio' { return "Servicio '$($C.Servicio)': inicio = $($C.Inicio) y detenerlo" }
        'Tarea'    { return "Deshabilitar tarea(s): $($C.Tarea)" }
        'Env'      { return "Variable de entorno de usuario $($C.Variable)=$($C.Valor)" }
        'Firewall' { return "Firewall: bloquear salida del servicio $($C.ServicioFw) (regla $($C.Regla))" }
        'FirewallPrograma' { return "Firewall: bloquear toda conexión saliente de $($C.Programa)" }
        'Inicio'   { return "Quitar del inicio de Windows (igual que el Administrador de tareas): $($C.Name)" }
        'EventLog' { return "wevtutil sl `"$($C.Log)`" /e:false" }
        'Texto'    { return "En $($C.Archivo): `"$($C.Clave)`": $($C.Valor)" }
        default    { return $C.Nota }
    }
}

function New-Resultado($C, $estado, $actual, $esperado) {
    [pscustomobject]@{
        Id = $C.Id; Categoria = $C.Categoria; Severidad = $C.Severidad; Nivel = $C.Nivel
        Tipo = $C.Tipo; Admin = [bool]$C.Admin; Titulo = $C.Titulo; Porque = $C.Porque
        Estado = $estado; Actual = $actual; Esperado = $esperado
        Accion = (Get-AccionTexto $C); Nota = $C.Nota
    }
}

# ------------------------------------------------------------------ aplicar (con respaldo)
function Set-RegValor($Path, $Name, $Valor, $Tipo) {
    if (-not (Test-Path -LiteralPath $Path)) { New-Item -Path $Path -Force | Out-Null }
    New-ItemProperty -LiteralPath $Path -Name $Name -Value $Valor -PropertyType $Tipo -Force | Out-Null
}

function Invoke-AplicarControl {
    # Devuelve un objeto de respaldo con el estado previo, o lanza excepción.
    param([Parameter(Mandatory)]$C)
    $b = [ordered]@{ Id = $C.Id; Tipo = $C.Tipo }
    switch ($C.Tipo) {
        'Reg' {
            $r = Get-RegActual $C.Path $C.Name
            $b.Path = $C.Path; $b.Name = $C.Name; $b.Existia = $r.Existe; $b.Valor = $r.Valor; $b.TipoValor = $r.Tipo
            Set-RegValor $C.Path $C.Name $C.Valor $C.TipoValor
        }
        'Servicio' {
            $key = "HKLM:\SYSTEM\CurrentControlSet\Services\$($C.Servicio)"
            $prev = Get-RegActual $key 'Start'
            $b.Servicio = $C.Servicio; $b.Start = $prev.Valor
            $s = Get-Service -Name $C.Servicio -ErrorAction SilentlyContinue
            if ($s) { $b.EstabaCorriendo = ($s.Status -eq 'Running') }
            Stop-Service -Name $C.Servicio -Force -ErrorAction SilentlyContinue
            try { Set-Service -Name $C.Servicio -StartupType Disabled -ErrorAction Stop }
            catch { Set-ItemProperty -LiteralPath $key -Name Start -Value 4 -Type DWord -ErrorAction Stop }
        }
        'Tarea' {
            $lista = @()
            foreach ($t in @(Get-TareasCoincidentes $C.Tarea)) {
                $lista += [ordered]@{ TaskPath = $t.TaskPath; TaskName = $t.TaskName; Estado = $t.State.ToString() }
                if ($t.State -ne 'Disabled') { Disable-ScheduledTask -TaskPath $t.TaskPath -TaskName $t.TaskName -ErrorAction Stop | Out-Null }
            }
            $b.Tareas = $lista
        }
        'Env' {
            $b.Variable = $C.Variable; $b.Valor = [Environment]::GetEnvironmentVariable($C.Variable, 'User')
            [Environment]::SetEnvironmentVariable($C.Variable, $C.Valor, 'User')
        }
        'Inicio' {
            $r = Get-RegActual $C.Path $C.Name
            $b.Path = $C.Path; $b.Name = $C.Name; $b.Existia = $r.Existe
            if ($r.Valor -is [byte[]]) { $b.Valor = [Convert]::ToBase64String($r.Valor) } else { $b.Valor = $null }
            $nuevo = New-Object byte[] 12; $nuevo[0] = 3
            [BitConverter]::GetBytes([DateTime]::UtcNow.ToFileTimeUtc()).CopyTo($nuevo, 4)
            Set-RegValor $C.Path $C.Name $nuevo 'Binary'
        }
        { $_ -in 'Firewall', 'FirewallPrograma' } {
            $b.Regla = $C.Regla
            if (-not (Get-NetFirewallRule -DisplayName $C.Regla -ErrorAction SilentlyContinue)) {
                if ($C.Tipo -eq 'FirewallPrograma') {
                    New-NetFirewallRule -Name $C.Regla -DisplayName $C.Regla -Description "des-telemetria: bloquear salida de $($C.Programa)" `
                        -Direction Outbound -Action Block -Profile Any `
                        -Program ([Environment]::ExpandEnvironmentVariables($C.Programa)) -ErrorAction Stop | Out-Null
                } else {
                    New-NetFirewallRule -Name $C.Regla -DisplayName $C.Regla -Description "des-telemetria: bloquear salida de $($C.ServicioFw)" `
                        -Direction Outbound -Action Block -Profile Any `
                        -Program '%SystemRoot%\System32\svchost.exe' -Service $C.ServicioFw -ErrorAction Stop | Out-Null
                }
                $b.Creada = $true
            } else {
                Enable-NetFirewallRule -DisplayName $C.Regla; $b.Creada = $false
            }
        }
        'EventLog' {
            $l = Get-WinEvent -ListLog $C.Log -ErrorAction Stop
            $b.Log = $C.Log; $b.Habilitado = $l.IsEnabled
            & wevtutil.exe sl "$($C.Log)" /e:false | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "wevtutil devolvió $LASTEXITCODE" }
        }
        'Texto' {
            $f = Expand-Ruta $C.Archivo
            $txt = [IO.File]::ReadAllText($f)
            $b.Archivo = $f; $b.Contenido = $txt
            $patron = '("' + [regex]::Escape($C.Clave) + '"\s*:\s*)([^,\r\n}]+)'
            if ([regex]::IsMatch($txt, $patron)) {
                $nuevo = [regex]::Replace($txt, $patron, '${1}' + $C.Valor)
            } else {
                $i = $txt.IndexOf('{')
                if ($i -lt 0) { throw "No es un JSON válido: $f" }
                $resto = $txt.Substring($i + 1)
                $coma = ','
                if ($resto.Trim() -match '^}') { $coma = '' }
                $nuevo = $txt.Substring(0, $i + 1) + "`r`n    `"$($C.Clave)`": $($C.Valor)$coma" + $resto
            }
            [IO.File]::WriteAllText($f, $nuevo, (New-Object Text.UTF8Encoding($false)))
        }
        default { throw "Tipo '$($C.Tipo)' no aplicable automáticamente" }
    }
    return [pscustomobject]$b
}

# ------------------------------------------------------------------ revertir
function Invoke-RevertirControl {
    param([Parameter(Mandatory)]$B)
    switch ($B.Tipo) {
        'Reg' {
            if ($B.Existia) {
                $tipo = $B.TipoValor; if (-not $tipo) { $tipo = 'DWord' }
                Set-RegValor $B.Path $B.Name $B.Valor $tipo
            } elseif (Test-Path -LiteralPath $B.Path) {
                Remove-ItemProperty -LiteralPath $B.Path -Name $B.Name -ErrorAction SilentlyContinue
            }
        }
        'Servicio' {
            if ($null -ne $B.Start) {
                Set-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$($B.Servicio)" -Name Start -Value ([int]$B.Start) -Type DWord
            }
            if ($B.EstabaCorriendo) { Start-Service -Name $B.Servicio -ErrorAction SilentlyContinue }
        }
        'Tarea' {
            foreach ($t in $B.Tareas) {
                if ($t.Estado -ne 'Disabled') { Enable-ScheduledTask -TaskPath $t.TaskPath -TaskName $t.TaskName -ErrorAction Stop | Out-Null }
            }
        }
        'Env' { [Environment]::SetEnvironmentVariable($B.Variable, $B.Valor, 'User') }
        { $_ -in 'Firewall', 'FirewallPrograma' } { if ($B.Creada) { Remove-NetFirewallRule -DisplayName $B.Regla -ErrorAction SilentlyContinue } }
        'Inicio' {
            if ($B.Existia -and $B.Valor) { Set-RegValor $B.Path $B.Name ([Convert]::FromBase64String($B.Valor)) 'Binary' }
            elseif (Test-Path -LiteralPath $B.Path) { Remove-ItemProperty -LiteralPath $B.Path -Name $B.Name -ErrorAction SilentlyContinue }
        }
        'EventLog' { if ($B.Habilitado) { & wevtutil.exe sl "$($B.Log)" /e:true | Out-Null } }
        'Texto' { [IO.File]::WriteAllText($B.Archivo, $B.Contenido, (New-Object Text.UTF8Encoding($false))) }
        # Herramientas de espacio y enlaces de la app: el archivo vuelve desde la papelera.
        'Archivo' {
            if (Test-Path -LiteralPath $B.Original) { throw "Ya existe algo en la ruta original: $($B.Original)" }
            $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
            $dir = "$([IO.Path]::GetPathRoot($B.Original))`$Recycle.Bin\$sid"
            $cand = foreach ($i in @(Get-ChildItem -LiteralPath $dir -Force -Filter '$I*' -ErrorAction SilentlyContinue)) {
                $b = [IO.File]::ReadAllBytes($i.FullName)
                $orig = if ([BitConverter]::ToInt64($b, 0) -ge 2) { [Text.Encoding]::Unicode.GetString($b, 28, ([BitConverter]::ToInt32($b, 24) - 1) * 2) } else { [Text.Encoding]::Unicode.GetString($b, 24, 520).TrimEnd([char]0) }
                if ($orig -ieq $B.Original) { [pscustomobject]@{ Meta = $i.FullName; Datos = Join-Path $dir ('$R' + $i.Name.Substring(2)); Borrado = [DateTime]::FromFileTime([BitConverter]::ToInt64($b, 16)) } }
            }
            $c = @($cand | Where-Object { Test-Path -LiteralPath $_.Datos } | Sort-Object Borrado -Descending) | Select-Object -First 1
            if (-not $c) { throw "No está en la papelera: $($B.Original)" }
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $B.Original) | Out-Null
            Move-Item -LiteralPath $c.Datos -Destination $B.Original
            Remove-Item -LiteralPath $c.Meta -Force -ErrorAction SilentlyContinue
        }
        'Enlace' {
            if (Test-Path -LiteralPath $B.Original) { throw "Ya existe algo en la ruta original: $($B.Original)" }
            if ($B.EsDirectorio) { & cmd.exe /c mklink /J "$($B.Original)" "$($B.Destino)" | Out-Null }
            else { New-Item -ItemType SymbolicLink -Path $B.Original -Target $B.Destino | Out-Null }
        }
        'PathEnv' {
            # Se restaura el valor CRUDO con su tipo (REG_EXPAND_SZ conserva las %VARIABLES%).
            $clave = if ($B.Ambito -eq 'User') { 'HKCU:\Environment' } else { 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Environment' }
            $tipo = if ($B.Clase -eq 'String') { 'String' } else { 'ExpandString' }
            Set-ItemProperty -LiteralPath $clave -Name 'Path' -Value $B.Valor -Type $tipo
        }
        'Cuarentena' {
            # Deshace el XOR (0xA5) de la cuarentena, comprueba el SHA-256 y recupera la marca de descarga.
            if (Test-Path -LiteralPath $B.Original) { throw "Ya existe algo en la ruta original: $($B.Original)" }
            $datos = [IO.File]::ReadAllBytes($B.Archivo)
            for ($i = 0; $i -lt $datos.Length; $i++) { $datos[$i] = $datos[$i] -bxor 0xA5 }
            $sha = -join ([Security.Cryptography.SHA256]::Create().ComputeHash($datos) | ForEach-Object { $_.ToString('X2') })
            if ($B.Sha256 -and $sha -ne $B.Sha256) { throw "El archivo de cuarentena está dañado (SHA-256 distinto)" }
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $B.Original) | Out-Null
            [IO.File]::WriteAllBytes($B.Original, $datos)
            if ($B.Zona) { Set-Content -LiteralPath $B.Original -Stream 'Zone.Identifier' -Value $B.Zona }
            Remove-Item -LiteralPath $B.Archivo
            Remove-Item -LiteralPath ([IO.Path]::ChangeExtension($B.Archivo, '.json')) -ErrorAction SilentlyContinue
        }
        'Eliminado' { throw 'Se eliminó definitivamente: no se puede restaurar' }
        'Defender'  { throw 'Lo retiró Defender: se recupera en Seguridad de Windows > Historial de protección' }
    }
}

# ------------------------------------------------------------------ informe
function Export-Informe {
    param([Parameter(Mandatory)]$Resultados, [Parameter(Mandatory)][string]$Carpeta, [string]$Prefijo = 'auditoria')
    if (-not (Test-Path $Carpeta)) { New-Item -ItemType Directory -Path $Carpeta | Out-Null }
    $ts = Get-Date -Format 'yyyyMMdd-HHmmss'
    $base = Join-Path $Carpeta "$Prefijo-$ts"
    $Resultados | ConvertTo-Json -Depth 4 | Out-File -FilePath "$base.json" -Encoding utf8

    $os = Get-CimInstance Win32_OperatingSystem
    $dv = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion').DisplayVersion
    $sb = New-Object Text.StringBuilder
    [void]$sb.AppendLine("# Auditoría de telemetría y privacidad")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("- Fecha: $(Get-Date -Format 'yyyy-MM-dd HH:mm')")
    [void]$sb.AppendLine("- Sistema: $($os.Caption) $dv (build $($os.BuildNumber))")
    [void]$sb.AppendLine("- Ejecutado como administrador: $(Test-EsAdmin)")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("## Resumen")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("| Estado | Cantidad |")
    [void]$sb.AppendLine("|---|---|")
    foreach ($g in ($Resultados | Group-Object Estado | Sort-Object Name)) { [void]$sb.AppendLine("| $($g.Name) | $($g.Count) |") }
    [void]$sb.AppendLine("")
    $exp = @($Resultados | Where-Object Estado -eq 'EXPUESTO')
    [void]$sb.AppendLine("Expuestos por severidad: Alta $(@($exp | ? Severidad -eq 'Alta').Count) · Media $(@($exp | ? Severidad -eq 'Media').Count) · Baja $(@($exp | ? Severidad -eq 'Baja').Count)")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("Leyenda: **EXPUESTO** = recolección activa o sin bloquear · **OK** = ya protegido · **REVISAR** = requiere acción manual en la app · **N/A** = no aplica (app no instalada).")
    [void]$sb.AppendLine("")
    foreach ($cat in ($Resultados | Group-Object Categoria)) {
        [void]$sb.AppendLine("## $($cat.Name)")
        [void]$sb.AppendLine("")
        [void]$sb.AppendLine("| Id | Sev. | Estado | Hallazgo | Actual | Esperado | Nivel | Admin |")
        [void]$sb.AppendLine("|---|---|---|---|---|---|---|---|")
        foreach ($r in $cat.Group) {
            $tit = ($r.Titulo -replace '\|', '/')
            [void]$sb.AppendLine("| $($r.Id) | $($r.Severidad) | **$($r.Estado)** | $tit | $($r.Actual -replace '\|','/') | $($r.Esperado -replace '\|','/') | $($r.Nivel) | $(if($r.Admin){'Sí'}else{'No'}) |")
        }
        [void]$sb.AppendLine("")
        $pend = @($cat.Group | Where-Object { $_.Estado -in 'EXPUESTO', 'REVISAR', 'ERROR' })
        if ($pend.Count) {
            [void]$sb.AppendLine("### Qué hacer")
            [void]$sb.AppendLine("")
            foreach ($r in $pend) {
                [void]$sb.AppendLine("- **$($r.Id) · $($r.Titulo)**  ")
                [void]$sb.AppendLine("  Por qué: $($r.Porque)  ")
                if ($r.Tipo -ne 'Manual') { [void]$sb.AppendLine("  Acción: ``$($r.Accion)``  ") }
                if ($r.Nota) { [void]$sb.AppendLine("  Nota: $($r.Nota)") }
            }
            [void]$sb.AppendLine("")
        }
    }
    ($sb.ToString() -replace 'S-1-5-21-[\d-]+', 'S-1-5-21-…') | Out-File -FilePath "$base.md" -Encoding utf8
    return "$base.md"
}

Export-ModuleMember -Function Test-EsAdmin, Get-Catalogo, Get-EstadoControl, Invoke-AplicarControl, Invoke-RevertirControl, Export-Informe
