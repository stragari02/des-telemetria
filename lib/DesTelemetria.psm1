# Shared engine of des-telemetria. Compatible with Windows PowerShell 5.1.

$script:Root = Split-Path -Parent $PSScriptRoot
$script:DataDir = Join-Path $script:Root 'data'
$script:Utf8 = New-Object Text.UTF8Encoding($false)

function Test-IsAdmin {
    $p = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    return $p.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-Val($obj, [string]$prop) {
    if ($null -ne $obj -and $obj.PSObject.Properties.Name -contains $prop) { return $obj.$prop }
    return $null
}

# ------------------------------------------------------------------ language
# The English text is the key. The other languages live in lang\<code>\*.json (the same files the app
# uses). Keys are compared case-sensitively, like in the app.
$script:Lang = 'en'
$script:Strings = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([StringComparer]::Ordinal)

function Get-AvailableLanguages {
    $l = @('en')
    $dir = Join-Path $script:Root 'lang'
    if (Test-Path -LiteralPath $dir) { $l += @(Get-ChildItem -LiteralPath $dir -Directory | ForEach-Object Name) }
    return $l
}

function Get-Setting([string]$Name) {
    $f = Join-Path $script:DataDir 'settings.json'
    if (-not (Test-Path -LiteralPath $f)) { return $null }
    try { return Get-Val (Get-Content -LiteralPath $f -Raw -Encoding UTF8 | ConvertFrom-Json) $Name } catch { return $null }
}

function Set-Language {
    # Language of the messages and of the report. Without -Code, the one chosen in the app (data\settings.json);
    # English by default.
    param([string]$Code)
    if (-not $Code) { $Code = Get-Setting 'Language' }
    if (-not $Code -or (Get-AvailableLanguages) -notcontains $Code) { $Code = 'en' }
    $script:Lang = $Code
    $script:Strings.Clear()
    if ($Code -eq 'en') { return }
    foreach ($f in @(Get-ChildItem -LiteralPath (Join-Path $script:Root "lang\$Code") -Filter '*.json' -ErrorAction SilentlyContinue)) {
        try {
            $o = Get-Content -LiteralPath $f.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
            foreach ($p in $o.PSObject.Properties) {
                if (-not $p.Name.StartsWith('_') -and $p.Value -is [string] -and $p.Value) { $script:Strings[$p.Name] = $p.Value }
            }
        } catch { Write-Warning "lang\$Code\$($f.Name): $($_.Exception.Message)" }
    }
}

function Get-Language { $script:Lang }

function T([string]$Text) {
    # T 'English text' or T 'Text with {0}' $value
    $s = $null
    if (-not $script:Strings.TryGetValue($Text, [ref]$s)) { $s = $Text }
    if ($args.Count) { return ($s -f $args) }
    return $s
}

# ------------------------------------------------------------------ data from the Spanish version
# Same conversion as Core\Migration.cs in the app, with the map of lib\legacy.json: the old folders
# (respaldos, escaneo, cuarentena, reportes) are converted to the English names and fields, and then moved,
# untouched, to legacy\. Whatever already exists is never overwritten.
$script:Legacy = $null

function Get-LegacyMap {
    if (-not $script:Legacy) {
        $f = Join-Path $PSScriptRoot 'legacy.json'
        if (-not (Test-Path -LiteralPath $f)) { return $null }
        $script:Legacy = Get-Content -LiteralPath $f -Raw -Encoding UTF8 | ConvertFrom-Json
    }
    return $script:Legacy
}

function ConvertFrom-LegacyFileName([string]$Name) {
    $m = Get-LegacyMap
    if (-not $m) { return $Name }
    foreach ($p in @($m.FilePrefixes.PSObject.Properties | Sort-Object { $_.Name.Length } -Descending)) {
        if ($Name.StartsWith($p.Name, [StringComparison]::OrdinalIgnoreCase)) { return $p.Value + $Name.Substring($p.Name.Length) }
    }
    return $Name
}

function ConvertFrom-LegacyRecord {
    # Spanish field names and values → English. Records that are already in English pass through unchanged.
    param($Node, [string]$Key)
    $m = Get-LegacyMap
    if ($null -eq $Node -or -not $m) { return , $Node }
    if ($Node -is [System.Management.Automation.PSCustomObject]) {
        $r = [ordered]@{}
        foreach ($p in $Node.PSObject.Properties) {
            $nk = Get-Val $m.Keys $p.Name; if (-not $nk) { $nk = $p.Name }
            $r[$nk] = ConvertFrom-LegacyRecord -Node $p.Value -Key $nk
        }
        return , [pscustomobject]$r
    }
    if ($Node -is [array]) {
        $a = New-Object System.Collections.ArrayList
        foreach ($x in $Node) { [void]$a.Add((ConvertFrom-LegacyRecord -Node $x -Key $Key)) }
        return , $a.ToArray()
    }
    if ($Node -is [string] -and $Key) {
        $vm = Get-Val $m.Values $Key
        if ($vm) { $mapped = Get-Val $vm $Node; if ($mapped) { return $mapped } }
        if ($Key -eq 'Session') { return ConvertFrom-LegacyFileName $Node }
        if ($Key -eq 'File' -and $Node -match '\\cuarentena\\') {
            $s = $Node -replace '\\cuarentena\\', '\quarantine\'
            if ($s -match '\.cuarentena$') { $s = $s.Substring(0, $s.Length - '.cuarentena'.Length) + '.quarantine' }
            return $s
        }
    }
    return , $Node
}

function Write-JsonFile([string]$Path, $Object) {
    [IO.File]::WriteAllText($Path, (ConvertTo-Json -InputObject $Object -Depth 12), $script:Utf8)
}

function Invoke-LegacyMigration {
    $m = Get-LegacyMap
    if (-not $m) { return }
    $log = New-Object System.Collections.Generic.List[string]
    foreach ($f in $m.Folders.PSObject.Properties) {
        $old = Join-Path $script:Root $f.Name
        if (-not (Test-Path -LiteralPath $old)) { continue }
        $new = Join-Path $script:Root $f.Value
        try {
            New-Item -ItemType Directory -Force -Path $new | Out-Null
            switch ($f.Name) {
                'respaldos' {
                    foreach ($x in @(Get-ChildItem -LiteralPath $old -Filter '*.json' -File)) {
                        $t = Join-Path $new (ConvertFrom-LegacyFileName $x.Name)
                        if (Test-Path -LiteralPath $t) { continue }
                        Write-JsonFile $t (ConvertFrom-LegacyRecord -Node (Get-Content -LiteralPath $x.FullName -Raw -Encoding UTF8 | ConvertFrom-Json))
                        $log.Add("$($x.Name) → backups/$(Split-Path -Leaf $t)")
                    }
                }
                'cuarentena' {
                    foreach ($x in @(Get-ChildItem -LiteralPath $old -File)) {
                        if ($x.Extension -eq '.cuarentena') {
                            $t = Join-Path $new ($x.BaseName + '.quarantine')
                            if (-not (Test-Path -LiteralPath $t)) { Copy-Item -LiteralPath $x.FullName -Destination $t; $log.Add("$($x.Name) → quarantine/$(Split-Path -Leaf $t)") }
                        } elseif ($x.Extension -eq '.json') {
                            $t = Join-Path $new $x.Name
                            if (-not (Test-Path -LiteralPath $t)) {
                                Write-JsonFile $t (ConvertFrom-LegacyRecord -Node (Get-Content -LiteralPath $x.FullName -Raw -Encoding UTF8 | ConvertFrom-Json))
                                $log.Add("$($x.Name) → quarantine/$($x.Name)")
                            }
                        }
                    }
                }
                'escaneo' {
                    foreach ($d in $m.DataFiles.PSObject.Properties) {
                        $s = Join-Path $old $d.Name; $t = Join-Path $new $d.Value
                        if (-not (Test-Path -LiteralPath $s) -or (Test-Path -LiteralPath $t)) { continue }
                        try {
                            Write-JsonFile $t (ConvertFrom-LegacyRecord -Node (Get-Content -LiteralPath $s -Raw -Encoding UTF8 | ConvertFrom-Json))
                            $log.Add("$($d.Name) → data/$($d.Value)")
                        } catch { $log.Add("$($d.Name): $($_.Exception.Message)") }
                    }
                    $theme = Join-Path $old 'tema.json'
                    if (Test-Path -LiteralPath $theme) {
                        try {
                            $id = Get-Val (Get-Content -LiteralPath $theme -Raw -Encoding UTF8 | ConvertFrom-Json) 'Id'
                            $sp = Join-Path $new 'settings.json'
                            $settings = [ordered]@{}
                            if (Test-Path -LiteralPath $sp) { (Get-Content -LiteralPath $sp -Raw -Encoding UTF8 | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $settings[$_.Name] = $_.Value } }
                            if ($id -and -not $settings.Contains('Theme')) {
                                $mapped = Get-Val $m.Themes $id; if (-not $mapped) { $mapped = $id }
                                $settings['Theme'] = $mapped
                                Write-JsonFile $sp ([pscustomobject]$settings)
                                $log.Add("tema.json → data/settings.json (Theme = $mapped)")
                            }
                        } catch { $log.Add("tema.json: $($_.Exception.Message)") }
                    }
                }
                'reportes' {
                    foreach ($x in @(Get-ChildItem -LiteralPath $old -File)) {
                        $t = Join-Path $new (ConvertFrom-LegacyFileName $x.Name)
                        if (Test-Path -LiteralPath $t) { continue }
                        Copy-Item -LiteralPath $x.FullName -Destination $t
                        $log.Add("$($x.Name) → reports/$(Split-Path -Leaf $t)")
                    }
                }
            }
            $legacy = Join-Path $script:Root 'legacy'
            New-Item -ItemType Directory -Force -Path $legacy | Out-Null
            $target = Join-Path $legacy $f.Name
            if (Test-Path -LiteralPath $target) { $target += '-' + (Get-Date -Format 'yyyyMMdd-HHmmss') }
            try { Move-Item -LiteralPath $old -Destination $target -ErrorAction Stop; $log.Add("$($f.Name)/ → legacy/$(Split-Path -Leaf $target)/ (originals, untouched)") }
            catch { $log.Add("$($f.Name)/ stays in place for now: $($_.Exception.Message)") }
        } catch { $log.Add("$($f.Name): $($_.Exception.Message)") }
    }
    if ($log.Count) {
        New-Item -ItemType Directory -Force -Path $script:DataDir | Out-Null
        [IO.File]::AppendAllLines((Join-Path $script:DataDir 'migration.log'), [string[]](@("--- $(Get-Date -Format o)") + $log), $script:Utf8)
        Write-Host (T 'Data from the previous version was converted (details in data\migration.log; the originals are in legacy\).') -ForegroundColor DarkCyan
    }
}

# ------------------------------------------------------------------ dynamic catalog (rules)
# A rule adds its controls only if its software is on THIS computer (installed programs, services, paths
# or commands in the PATH). Same behavior as Core/Rules.cs in the app.
function Get-ComputerInventory {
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
    $svc = New-Object System.Collections.Generic.List[string]
    foreach ($s in @(Get-Service -ErrorAction SilentlyContinue)) { $svc.Add($s.Name); $svc.Add($s.DisplayName) }
    return @{ Programs = $prog; Services = $svc }
}

function Test-RuleDetected($D, $Inventory) {
    if (-not $D) { return $false }
    $pp = Get-Val $D 'Programs'; $ps = Get-Val $D 'Services'
    if ($pp) { foreach ($x in $Inventory.Programs) { if ($x -match $pp) { return $true } } }
    if ($ps) { foreach ($x in $Inventory.Services) { if ($x -match $ps) { return $true } } }
    foreach ($r in @(Get-Val $D 'Paths')) {
        if ($r -and (Test-Path -LiteralPath ([Environment]::ExpandEnvironmentVariables($r)))) { return $true }
    }
    foreach ($c in @(Get-Val $D 'Commands')) {
        if ($c -and (Get-Command $c -CommandType Application -ErrorAction SilentlyContinue)) { return $true }
    }
    return $false
}

function Expand-Rules($Rules) {
    $Rules = @($Rules | Where-Object { $_ })
    if (-not $Rules.Count) { return @() }
    $inv = Get-ComputerInventory
    foreach ($r in $Rules) {
        if (Test-RuleDetected (Get-Val $r 'Detect') $inv) { @($r.Controls) }
    }
}

function Get-Catalog {
    # Fixed catalog + rules whose software is on this computer + what the app's last scan detected
    # (data\detected.json), if it exists. Title/Why/Note in the current language.
    param([string]$Path = (Join-Path $script:Root 'catalog.json'), [switch]$NoScan)
    $cat = Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json
    $controls = @($cat.Controls)
    $ids = @{}; foreach ($c in $controls) { $ids[$c.Id] = $true }
    foreach ($c in @(Expand-Rules (Get-Val $cat 'Rules'))) {
        if (-not $ids.ContainsKey($c.Id)) { $ids[$c.Id] = $true; $controls += $c }
    }
    $det = Join-Path $script:DataDir 'detected.json'
    if (-not $NoScan -and (Test-Path -LiteralPath $det)) {
        $controls += @((Get-Content -LiteralPath $det -Raw -Encoding UTF8 | ConvertFrom-Json).Controls)
    }
    foreach ($c in $controls) {
        $props = $c.PSObject.Properties.Name
        if ($props -notcontains 'Admin') {
            $req = $false
            switch ($c.Type) {
                'Reg'             { $req = $c.Path -like 'HKLM:*' }
                'Startup'         { $req = $c.Path -like 'HKLM:*' }
                'Service'         { $req = $true }
                'Task'            { $req = $true }
                'Firewall'        { $req = $true }
                'FirewallProgram' { $req = $true }
                'EventLog'        { $req = $true }
            }
            $c | Add-Member -NotePropertyName Admin -NotePropertyValue $req
        }
        if ($props -notcontains 'Note') { $c | Add-Member -NotePropertyName Note -NotePropertyValue '' }
        $tr = Get-Val (Get-Val $c 'Translations') $script:Lang
        if ($tr) {
            foreach ($f in 'Title', 'Why', 'Note') { $v = Get-Val $tr $f; if ($v) { $c.$f = $v } }
        }
        $c
    }
}

# ------------------------------------------------------------------ reading the state
function Get-RegCurrent([string]$Path, [string]$Name) {
    if (-not (Test-Path -LiteralPath $Path)) { return @{ Exists = $false; Value = $null; Kind = $null } }
    $k = Get-Item -LiteralPath $Path
    if ($k.GetValueNames() -notcontains $Name) { return @{ Exists = $false; Value = $null; Kind = $null } }
    return @{ Exists = $true; Value = $k.GetValue($Name); Kind = $k.GetValueKind($Name).ToString() }
}

function Get-MatchingTasks([string]$Pattern) {
    Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object { ($_.TaskPath + $_.TaskName) -like $Pattern }
}

function Expand-PathText([string]$r) { [Environment]::ExpandEnvironmentVariables($r) }

function Get-ControlState {
    param([Parameter(Mandatory)]$C)
    $state = 'ERROR'; $current = ''; $expected = ''
    try {
        $req = Get-Val $C 'RequiresPath'
        if ($req -and -not (Test-Path -LiteralPath $req)) {
            return New-Result $C 'N/A' (T 'App not installed') ''
        }
        switch ($C.Type) {
            'Reg' {
                $expected = [string]$C.Value
                $r = Get-RegCurrent $C.Path $C.Name
                if (-not $r.Exists) { $current = T '<not set>' } else { $current = [string]$r.Value }
                if ($r.Exists -and ([string]$r.Value -eq [string]$C.Value)) { $state = 'OK' } else { $state = 'EXPOSED' }
            }
            'Service' {
                $expected = $C.StartType
                $s = Get-Service -Name $C.Service -ErrorAction SilentlyContinue
                if (-not $s) { return New-Result $C 'N/A' (T 'Service does not exist') $expected }
                $current = "$($s.StartType) / $($s.Status)"
                if ($s.StartType.ToString() -eq $C.StartType) { $state = 'OK' } else { $state = 'EXPOSED' }
            }
            'Task' {
                $expected = 'Disabled'
                $t = @(Get-MatchingTasks $C.Task)
                if ($t.Count -eq 0) { return New-Result $C 'N/A' (T 'Task does not exist') $expected }
                $act = @($t | Where-Object { $_.State -ne 'Disabled' })
                $current = T '{0} of {1} enabled' $act.Count $t.Count
                if ($act.Count -eq 0) { $state = 'OK' } else { $state = 'EXPOSED' }
            }
            'Env' {
                $expected = $C.Value
                $v = [Environment]::GetEnvironmentVariable($C.Variable, 'User')
                if (-not $v) { $v = [Environment]::GetEnvironmentVariable($C.Variable, 'Machine') }
                if ($v) { $current = $v } else { $current = T '<not set>' }
                if ($v -eq $C.Value) { $state = 'OK' } else { $state = 'EXPOSED' }
            }
            'Startup' {
                $expected = T 'Disabled at startup'
                $r = Get-RegCurrent $C.Path $C.Name
                $off = $r.Exists -and ($r.Value -is [byte[]]) -and $r.Value.Length -gt 0 -and (($r.Value[0] -band 1) -eq 1)
                if ($off) { $current = $expected; $state = 'OK' } else { $current = T 'Starts with Windows'; $state = 'EXPOSED' }
            }
            { $_ -in 'Firewall', 'FirewallProgram' } {
                $expected = T 'Block rule enabled'
                $r = @(Get-NetFirewallRule -DisplayName $C.Rule -ErrorAction SilentlyContinue | Where-Object Enabled -eq 'True')
                if ($r.Count -gt 0) { $current = T 'Exists'; $state = 'OK' } else { $current = T 'Does not exist'; $state = 'EXPOSED' }
            }
            'EventLog' {
                $expected = T 'Disabled'
                $l = Get-WinEvent -ListLog $C.Log -ErrorAction SilentlyContinue
                if (-not $l) { return New-Result $C 'N/A' (T 'Log does not exist') $expected }
                if ($l.IsEnabled) { $current = T 'Enabled ({0} events)' $l.RecordCount; $state = 'EXPOSED' } else { $current = T 'Disabled'; $state = 'OK' }
            }
            'Text' {
                $expected = $C.Value
                $f = Expand-PathText $C.File
                if (-not (Test-Path -LiteralPath $f)) { return New-Result $C 'N/A' (T 'File does not exist') $expected }
                $txt = [IO.File]::ReadAllText($f)
                $m = [regex]::Match($txt, '"' + [regex]::Escape($C.Key) + '"\s*:\s*([^,\r\n}]+)')
                if ($m.Success) { $current = $m.Groups[1].Value.Trim() } else { $current = T '<not set>' }
                if ($m.Success -and $current -eq $C.Value) { $state = 'OK' } else { $state = 'EXPOSED' }
            }
            'Manual' { $state = 'REVIEW'; $current = '-'; $expected = '-' }
        }
        if ($C.Level -eq 'Manual' -and $state -eq 'EXPOSED') { $state = 'REVIEW' }
    } catch {
        $current = T 'Error: {0}' $_.Exception.Message
    }
    return New-Result $C $state $current $expected
}

function Get-ActionText($C) {
    switch ($C.Type) {
        'Reg'             { return T 'Registry: {0}\{1} = {2} ({3})' $C.Path $C.Name $C.Value $C.ValueKind }
        'Service'         { return T "Service '{0}': start = {1} and stop it" $C.Service $C.StartType }
        'Task'            { return T 'Disable task(s): {0}' $C.Task }
        'Env'             { return T 'User environment variable {0}={1}' $C.Variable $C.Value }
        'Firewall'        { return T 'Firewall: block outbound traffic of the {0} service (rule {1})' $C.FirewallService $C.Rule }
        'FirewallProgram' { return T 'Firewall: block every outbound connection of {0}' $C.Program }
        'Startup'         { return T 'Remove from Windows startup (same as Task Manager): {0}' $C.Name }
        'EventLog'        { return "wevtutil sl `"$($C.Log)`" /e:false" }
        'Text'            { return T 'In {0}: "{1}": {2}' $C.File $C.Key $C.Value }
        default           { return $C.Note }
    }
}

function New-Result($C, $state, $current, $expected) {
    [pscustomobject]@{
        Id = $C.Id; Category = $C.Category; Severity = $C.Severity; Level = $C.Level
        Type = $C.Type; Admin = [bool]$C.Admin; Title = $C.Title; Why = $C.Why
        Status = $state; Current = $current; Expected = $expected
        Action = (Get-ActionText $C); Note = $C.Note
    }
}

# Status as shown to the user (the codes stay in English in the .json report).
function Get-StatusText([string]$Status) {
    switch ($Status) {
        'OK'      { T 'OK' }
        'EXPOSED' { T 'EXPOSED' }
        'REVIEW'  { T 'REVIEW' }
        'N/A'     { T 'N/A' }
        default   { T 'ERROR' }
    }
}

# ------------------------------------------------------------------ apply (with backup)
function Set-RegValue($Path, $Name, $Value, $Kind) {
    if (-not (Test-Path -LiteralPath $Path)) { New-Item -Path $Path -Force | Out-Null }
    New-ItemProperty -LiteralPath $Path -Name $Name -Value $Value -PropertyType $Kind -Force | Out-Null
}

function Invoke-ApplyControl {
    # Returns a backup object with the previous state, or throws.
    param([Parameter(Mandatory)]$C)
    $b = [ordered]@{ Id = $C.Id; Type = $C.Type }
    switch ($C.Type) {
        'Reg' {
            $r = Get-RegCurrent $C.Path $C.Name
            $b.Path = $C.Path; $b.Name = $C.Name; $b.Existed = $r.Exists; $b.Value = $r.Value; $b.ValueKind = $r.Kind
            Set-RegValue $C.Path $C.Name $C.Value $C.ValueKind
        }
        'Service' {
            $key = "HKLM:\SYSTEM\CurrentControlSet\Services\$($C.Service)"
            $prev = Get-RegCurrent $key 'Start'
            $b.Service = $C.Service; $b.Start = $prev.Value
            $s = Get-Service -Name $C.Service -ErrorAction SilentlyContinue
            if ($s) { $b.WasRunning = ($s.Status -eq 'Running') }
            Stop-Service -Name $C.Service -Force -ErrorAction SilentlyContinue
            try { Set-Service -Name $C.Service -StartupType Disabled -ErrorAction Stop }
            catch { Set-ItemProperty -LiteralPath $key -Name Start -Value 4 -Type DWord -ErrorAction Stop }
        }
        'Task' {
            $list = @()
            foreach ($t in @(Get-MatchingTasks $C.Task)) {
                $list += [ordered]@{ TaskPath = $t.TaskPath; TaskName = $t.TaskName; State = $t.State.ToString() }
                if ($t.State -ne 'Disabled') { Disable-ScheduledTask -TaskPath $t.TaskPath -TaskName $t.TaskName -ErrorAction Stop | Out-Null }
            }
            $b.Tasks = $list
        }
        'Env' {
            $b.Variable = $C.Variable; $b.Value = [Environment]::GetEnvironmentVariable($C.Variable, 'User')
            [Environment]::SetEnvironmentVariable($C.Variable, $C.Value, 'User')
        }
        'Startup' {
            $r = Get-RegCurrent $C.Path $C.Name
            $b.Path = $C.Path; $b.Name = $C.Name; $b.Existed = $r.Exists
            if ($r.Value -is [byte[]]) { $b.Value = [Convert]::ToBase64String($r.Value) } else { $b.Value = $null }
            $new = New-Object byte[] 12; $new[0] = 3
            [BitConverter]::GetBytes([DateTime]::UtcNow.ToFileTimeUtc()).CopyTo($new, 4)
            Set-RegValue $C.Path $C.Name $new 'Binary'
        }
        { $_ -in 'Firewall', 'FirewallProgram' } {
            $b.Rule = $C.Rule
            if (-not (Get-NetFirewallRule -DisplayName $C.Rule -ErrorAction SilentlyContinue)) {
                if ($C.Type -eq 'FirewallProgram') {
                    New-NetFirewallRule -Name $C.Rule -DisplayName $C.Rule -Description "des-telemetria: block outbound traffic of $($C.Program)" `
                        -Direction Outbound -Action Block -Profile Any `
                        -Program ([Environment]::ExpandEnvironmentVariables($C.Program)) -ErrorAction Stop | Out-Null
                } else {
                    New-NetFirewallRule -Name $C.Rule -DisplayName $C.Rule -Description "des-telemetria: block outbound traffic of $($C.FirewallService)" `
                        -Direction Outbound -Action Block -Profile Any `
                        -Program '%SystemRoot%\System32\svchost.exe' -Service $C.FirewallService -ErrorAction Stop | Out-Null
                }
                $b.Created = $true
            } else {
                Enable-NetFirewallRule -DisplayName $C.Rule; $b.Created = $false
            }
        }
        'EventLog' {
            $l = Get-WinEvent -ListLog $C.Log -ErrorAction Stop
            $b.Log = $C.Log; $b.Enabled = $l.IsEnabled
            & wevtutil.exe sl "$($C.Log)" /e:false | Out-Null
            if ($LASTEXITCODE -ne 0) { throw (T 'wevtutil returned {0}' $LASTEXITCODE) }
        }
        'Text' {
            $f = Expand-PathText $C.File
            $txt = [IO.File]::ReadAllText($f)
            $b.File = $f; $b.Content = $txt
            $pattern = '("' + [regex]::Escape($C.Key) + '"\s*:\s*)([^,\r\n}]+)'
            if ([regex]::IsMatch($txt, $pattern)) {
                $new = [regex]::Replace($txt, $pattern, '${1}' + $C.Value)
            } else {
                $i = $txt.IndexOf('{')
                if ($i -lt 0) { throw (T 'It is not valid JSON: {0}' $f) }
                $rest = $txt.Substring($i + 1)
                $comma = ','
                if ($rest.Trim() -match '^}') { $comma = '' }
                $new = $txt.Substring(0, $i + 1) + "`r`n    `"$($C.Key)`": $($C.Value)$comma" + $rest
            }
            [IO.File]::WriteAllText($f, $new, $script:Utf8)
        }
        default { throw (T "Type '{0}' cannot be applied automatically" $C.Type) }
    }
    return [pscustomobject]$b
}

# ------------------------------------------------------------------ revert
function Invoke-RevertControl {
    param([Parameter(Mandatory)]$B)
    switch ($B.Type) {
        'Reg' {
            if ($B.Existed) {
                $kind = $B.ValueKind; if (-not $kind) { $kind = 'DWord' }
                Set-RegValue $B.Path $B.Name $B.Value $kind
            } elseif (Test-Path -LiteralPath $B.Path) {
                Remove-ItemProperty -LiteralPath $B.Path -Name $B.Name -ErrorAction SilentlyContinue
            }
        }
        'Service' {
            if ($null -ne $B.Start) {
                Set-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$($B.Service)" -Name Start -Value ([int]$B.Start) -Type DWord
            }
            if ($B.WasRunning) { Start-Service -Name $B.Service -ErrorAction SilentlyContinue }
        }
        'Task' {
            foreach ($t in $B.Tasks) {
                if ($t.State -ne 'Disabled') { Enable-ScheduledTask -TaskPath $t.TaskPath -TaskName $t.TaskName -ErrorAction Stop | Out-Null }
            }
        }
        'Env' { [Environment]::SetEnvironmentVariable($B.Variable, $B.Value, 'User') }
        { $_ -in 'Firewall', 'FirewallProgram' } { if ($B.Created) { Remove-NetFirewallRule -DisplayName $B.Rule -ErrorAction SilentlyContinue } }
        'Startup' {
            if ($B.Existed -and $B.Value) { Set-RegValue $B.Path $B.Name ([Convert]::FromBase64String($B.Value)) 'Binary' }
            elseif (Test-Path -LiteralPath $B.Path) { Remove-ItemProperty -LiteralPath $B.Path -Name $B.Name -ErrorAction SilentlyContinue }
        }
        'EventLog' { if ($B.Enabled) { & wevtutil.exe sl "$($B.Log)" /e:true | Out-Null } }
        'Text' { [IO.File]::WriteAllText($B.File, $B.Content, $script:Utf8) }
        # Disk space and shortcut tools of the app: the file comes back from the recycle bin.
        'File' {
            if (Test-Path -LiteralPath $B.Original) { throw (T 'Something already exists at the original path: {0}' $B.Original) }
            $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
            $dir = "$([IO.Path]::GetPathRoot($B.Original))`$Recycle.Bin\$sid"
            $cand = foreach ($i in @(Get-ChildItem -LiteralPath $dir -Force -Filter '$I*' -ErrorAction SilentlyContinue)) {
                $bytes = [IO.File]::ReadAllBytes($i.FullName)
                $orig = if ([BitConverter]::ToInt64($bytes, 0) -ge 2) { [Text.Encoding]::Unicode.GetString($bytes, 28, ([BitConverter]::ToInt32($bytes, 24) - 1) * 2) } else { [Text.Encoding]::Unicode.GetString($bytes, 24, 520).TrimEnd([char]0) }
                if ($orig -ieq $B.Original) { [pscustomobject]@{ Meta = $i.FullName; Data = Join-Path $dir ('$R' + $i.Name.Substring(2)); Deleted = [DateTime]::FromFileTime([BitConverter]::ToInt64($bytes, 16)) } }
            }
            $c = @($cand | Where-Object { Test-Path -LiteralPath $_.Data } | Sort-Object Deleted -Descending) | Select-Object -First 1
            if (-not $c) { throw (T 'It is not in the recycle bin: {0}' $B.Original) }
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $B.Original) | Out-Null
            Move-Item -LiteralPath $c.Data -Destination $B.Original
            Remove-Item -LiteralPath $c.Meta -Force -ErrorAction SilentlyContinue
        }
        'Link' {
            if (Test-Path -LiteralPath $B.Original) { throw (T 'Something already exists at the original path: {0}' $B.Original) }
            if ($B.IsDirectory) { & cmd.exe /c mklink /J "$($B.Original)" "$($B.Target)" | Out-Null }
            else { New-Item -ItemType SymbolicLink -Path $B.Original -Target $B.Target | Out-Null }
        }
        'PathEnv' {
            # The RAW value is restored with its kind (REG_EXPAND_SZ keeps the %VARIABLES%).
            $key = if ($B.Scope -eq 'User') { 'HKCU:\Environment' } else { 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Environment' }
            $kind = if ($B.Kind -eq 'String') { 'String' } else { 'ExpandString' }
            Set-ItemProperty -LiteralPath $key -Name 'Path' -Value $B.Value -Type $kind
        }
        'Quarantine' {
            # Undoes the quarantine XOR (0xA5), checks the SHA-256 and restores the download mark.
            if (Test-Path -LiteralPath $B.Original) { throw (T 'Something already exists at the original path: {0}' $B.Original) }
            $data = [IO.File]::ReadAllBytes($B.File)
            for ($i = 0; $i -lt $data.Length; $i++) { $data[$i] = $data[$i] -bxor 0xA5 }
            $sha = -join ([Security.Cryptography.SHA256]::Create().ComputeHash($data) | ForEach-Object { $_.ToString('X2') })
            if ($B.Sha256 -and $sha -ne $B.Sha256) { throw (T 'The quarantine file is damaged (different SHA-256)') }
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $B.Original) | Out-Null
            [IO.File]::WriteAllBytes($B.Original, $data)
            if ($B.Zone) { Set-Content -LiteralPath $B.Original -Stream 'Zone.Identifier' -Value $B.Zone }
            Remove-Item -LiteralPath $B.File
            Remove-Item -LiteralPath ([IO.Path]::ChangeExtension($B.File, '.json')) -ErrorAction SilentlyContinue
        }
        'Deleted'  { throw (T 'It was deleted permanently: it cannot be restored') }
        'Defender' { throw (T 'Defender removed it: it is recovered in Windows Security > Protection history') }
    }
}

# ------------------------------------------------------------------ report
function Export-Report {
    param([Parameter(Mandatory)]$Results, [Parameter(Mandatory)][string]$Folder, [string]$Prefix = 'audit')
    if (-not (Test-Path $Folder)) { New-Item -ItemType Directory -Path $Folder | Out-Null }
    $ts = Get-Date -Format 'yyyyMMdd-HHmmss'
    $base = Join-Path $Folder "$Prefix-$ts"
    $Results | ConvertTo-Json -Depth 4 | Out-File -FilePath "$base.json" -Encoding utf8

    $os = Get-CimInstance Win32_OperatingSystem
    $dv = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion').DisplayVersion
    $yes = T 'Yes'; $no = T 'No'
    $sb = New-Object Text.StringBuilder
    [void]$sb.AppendLine("# $(T 'Telemetry and privacy audit')")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("- $(T 'Date'): $(Get-Date -Format 'yyyy-MM-dd HH:mm')")
    [void]$sb.AppendLine("- $(T 'System'): $($os.Caption) $dv (build $($os.BuildNumber))")
    [void]$sb.AppendLine("- $(T 'Run as administrator'): $(if (Test-IsAdmin) { $yes } else { $no })")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("## $(T 'Summary')")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("| $(T 'State') | $(T 'Count') |")
    [void]$sb.AppendLine("|---|---|")
    foreach ($g in ($Results | Group-Object Status | Sort-Object Name)) { [void]$sb.AppendLine("| $(Get-StatusText $g.Name) | $($g.Count) |") }
    [void]$sb.AppendLine("")
    $exp = @($Results | Where-Object Status -eq 'EXPOSED')
    [void]$sb.AppendLine((T 'Exposed by severity: High {0} · Medium {1} · Low {2}' @($exp | Where-Object Severity -eq 'High').Count @($exp | Where-Object Severity -eq 'Medium').Count @($exp | Where-Object Severity -eq 'Low').Count))
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine((T 'Legend: **EXPOSED** = active or unblocked collection · **OK** = already protected · **REVIEW** = needs manual action in the app · **N/A** = does not apply (app not installed).'))
    [void]$sb.AppendLine("")
    foreach ($cat in ($Results | Group-Object Category)) {
        [void]$sb.AppendLine("## $(T $cat.Name)")
        [void]$sb.AppendLine("")
        [void]$sb.AppendLine("| Id | $(T 'Sev.') | $(T 'State') | $(T 'Finding') | $(T 'Current') | $(T 'Expected') | $(T 'Level') | Admin |")
        [void]$sb.AppendLine("|---|---|---|---|---|---|---|---|")
        foreach ($r in $cat.Group) {
            $title = ($r.Title -replace '\|', '/')
            [void]$sb.AppendLine("| $($r.Id) | $(T $r.Severity) | **$(Get-StatusText $r.Status)** | $title | $($r.Current -replace '\|','/') | $($r.Expected -replace '\|','/') | $(T $r.Level) | $(if($r.Admin){$yes}else{$no}) |")
        }
        [void]$sb.AppendLine("")
        $pend = @($cat.Group | Where-Object { $_.Status -in 'EXPOSED', 'REVIEW', 'ERROR' })
        if ($pend.Count) {
            [void]$sb.AppendLine("### $(T 'What to do')")
            [void]$sb.AppendLine("")
            foreach ($r in $pend) {
                [void]$sb.AppendLine("- **$($r.Id) · $($r.Title)**  ")
                [void]$sb.AppendLine("  $(T 'Why'): $($r.Why)  ")
                if ($r.Type -ne 'Manual') { [void]$sb.AppendLine("  $(T 'Action'): ``$($r.Action)``  ") }
                if ($r.Note) { [void]$sb.AppendLine("  $(T 'Note'): $($r.Note)") }
            }
            [void]$sb.AppendLine("")
        }
    }
    ($sb.ToString() -replace 'S-1-5-21-[\d-]+', 'S-1-5-21-…') | Out-File -FilePath "$base.md" -Encoding utf8
    return "$base.md"
}

# Every script starts the same way: data from the Spanish version converted and the language loaded.
function Initialize-DesTelemetria {
    param([string]$Language)
    Set-Language $Language
    Invoke-LegacyMigration
}

Export-ModuleMember -Function Initialize-DesTelemetria, Set-Language, Get-Language, Get-AvailableLanguages, T, Test-IsAdmin, Get-Catalog,
    Get-ControlState, Get-StatusText, Invoke-ApplyControl, Invoke-RevertControl, Export-Report, ConvertFrom-LegacyRecord, ConvertFrom-LegacyFileName
