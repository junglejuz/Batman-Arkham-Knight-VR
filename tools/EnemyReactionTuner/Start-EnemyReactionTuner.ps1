<#
.SYNOPSIS
  Local, offline server for the AKVR Enemy Reaction Tuner (works with Batman: Arkham Knight closed or running).

.DESCRIPTION
  Serves tools\EnemyReactionTuner\index.html on http://localhost:<port>/ and gives the page two buttons:
    Save to Repo     -> integrations\Roomscale\akvr_enemy_reactions.json
    Export to Game   -> the repo file AND <GameRoot>\Binaries\Win64\akvr_enemy_reactions.json
  MotionCombat.cs polls the game copy twice a second, so an export while the game runs applies on the next punch.
  Listens on localhost only; every API call must carry the per-launch token embedded in the served page.
#>
param(
    [string]$GameRoot,
    [int]$Port = 8765,
    [switch]$NoBrowser
)
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$repo = Split-Path -Parent (Split-Path -Parent $here)
$researchBank = Join-Path (Split-Path -Parent $repo) 'archive\private-research\.private-combat-research\350961\animation-research\enemy-motion-bank'
$repoJson = Join-Path $repo 'integrations\Roomscale\akvr_enemy_reactions.json'
$settingsPath = Join-Path $here 'tuner_settings.json'
$defaultGameRoot = 'K:\Gaming\New folder\steamapps\common\Batman Arkham Knight'
$utf8 = New-Object System.Text.UTF8Encoding $false

if (-not $GameRoot) {
    if (Test-Path -LiteralPath $settingsPath) {
        try { $GameRoot = (Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json).gameRoot } catch { }
    }
    if (-not $GameRoot) { $GameRoot = $defaultGameRoot }
}

function Get-GameJsonPath { Join-Path $script:GameRoot 'Binaries\Win64\akvr_enemy_reactions.json' }
function Test-GameRoot([string]$root) {
    return $root -and (Test-Path -LiteralPath (Join-Path $root 'Binaries\Win64\BatmanAK.exe') -PathType Leaf)
}
function Read-Text([string]$path) {
    if (Test-Path -LiteralPath $path -PathType Leaf) { return [IO.File]::ReadAllText($path, $utf8) }
    return $null
}
function Get-InstalledBank { Join-Path $script:GameRoot 'Binaries\Win64\akvr_imported_enemy_clips' }
function Get-ResearchClips {
    $manifest = Read-Text (Join-Path $researchBank 'import-results.json')
    if (!$manifest) { return }
    foreach ($entry in ($manifest | ConvertFrom-Json).checked) {
        if ($entry.tracks -cmatch '^AKVR_Shadow_[A-Za-z0-9_]{1,51}\.json$') {
            $name = [IO.Path]::GetFileNameWithoutExtension($entry.tracks)
            @{ name = $name; label = $entry.name; frames = $entry.frames; family = $entry.family
                canAssign = $entry.frames -ge 2 -and $entry.frames -le 2401
                requiresPairedActor = [bool]$entry.requiresPairedActor }
        }
    }
}
function Prepare-ResearchClip([string]$name, [string]$output = '') {
    $source = Join-Path $researchBank ($name + '.json')
    $rig = Join-Path (Split-Path -Parent $researchBank) 'arm-orientation-revision\rig-config.json'
    $prepare = Join-Path $here 'prepare-shadow-reaction.cjs'
    $arguments = @($prepare, $source, $rig)
    if ($output) { $arguments += $output }
    $result = & node @arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw 'Could not prepare this clip for the Knight enemy rig.' }
    return $result
}
# Write via a temp file in the same folder, then swap it in, so the game never reads a half-written file.
function Write-Atomic([string]$path, [string]$text) {
    $dir = Split-Path -Parent $path
    if (-not (Test-Path -LiteralPath $dir)) { throw "Folder not found: $dir" }
    $tmp = Join-Path $dir ('.akvr_enemy_reactions.' + [Guid]::NewGuid().ToString('N') + '.tmp')
    [IO.File]::WriteAllText($tmp, $text, $utf8)
    try {
        if (Test-Path -LiteralPath $path -PathType Leaf) { [IO.File]::Replace($tmp, $path, [NullString]::Value) }
        else { [IO.File]::Move($tmp, $path) }
    } finally {
        if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Force }
    }
}
function Get-Status {
    $found = Test-GameRoot $script:GameRoot
    $gameJson = if ($found) { Read-Text (Get-GameJsonPath) } else { $null }
    return [ordered]@{
        ok = $true
        gameRoot = $script:GameRoot
        gameFound = [bool]$found
        running = [bool](Get-Process -Name BatmanAK -ErrorAction SilentlyContinue)
        gameJson = $gameJson
        repoPath = $repoJson
    }
}
function Assert-ReactionJson([string]$text) {
    if ($text.Length -gt 262144) { throw 'JSON is too large.' }
    $doc = $text | ConvertFrom-Json
    if (-not $doc.gestures) { throw 'JSON has no "gestures" object.' }
    if ($doc.schemaVersion -ne 1) { throw 'Unsupported schemaVersion (expected 1).' }
}

$token = [Guid]::NewGuid().ToString('N')
$listener = $null
for ($p = $Port; $p -lt $Port + 10; $p++) {
    $candidate = New-Object System.Net.HttpListener
    $candidate.Prefixes.Add("http://localhost:$p/")
    try { $candidate.Start(); $listener = $candidate; $Port = $p; break } catch { $candidate.Close() }
}
if (-not $listener) { throw "No free port between $Port and $($Port + 9)." }
$url = "http://localhost:$Port/"
Write-Host "AKVR Enemy Reaction Tuner running at $url"
Write-Host "Repo JSON : $repoJson"
Write-Host "Game JSON : $(Get-GameJsonPath)$(if (-not (Test-GameRoot $GameRoot)) { '  (game folder not found - set it from the page)' })"
Write-Host 'Close this window (or press Ctrl+C) to stop.'

if (-not $NoBrowser) {
    # Prefer an app-style Edge window so it feels like a desktop tool; fall back to the default browser.
    $edge = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") |
        Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
    if ($edge) { Start-Process -FilePath $edge -ArgumentList "--app=$url" } else { Start-Process $url }
}

function Send([System.Net.HttpListenerResponse]$res, [int]$code, [string]$type, [string]$body) {
    $bytes = $utf8.GetBytes($body)
    $res.StatusCode = $code
    $res.ContentType = $type
    $res.Headers['Cache-Control'] = 'no-store'
    $res.ContentLength64 = $bytes.Length
    $res.OutputStream.Write($bytes, 0, $bytes.Length)
    $res.OutputStream.Close()
}
function SendJson($res, [int]$code, $obj) { Send $res $code 'application/json; charset=utf-8' ($obj | ConvertTo-Json -Depth 6 -Compress) }

try {
    while ($listener.IsListening) {
        $context = $listener.GetContext()
        $req = $context.Request
        $res = $context.Response
        try {
            $path = $req.Url.AbsolutePath
            if ($req.HttpMethod -eq 'GET' -and ($path -eq '/' -or $path -eq '/index.html')) {
                $html = [IO.File]::ReadAllText((Join-Path $here 'index.html'), $utf8).Replace('__AKVR_TOKEN__', $token)
                $encodedTracks = [Collections.Generic.List[string]]::new()
                if (Test-GameRoot $script:GameRoot) {
                    $trackPath = Join-Path $script:GameRoot 'Binaries\Win64\akvr_animation_import_probe.tracks.json'
                    $bank = Join-Path $script:GameRoot 'Binaries\Win64\akvr_imported_enemy_clips'
                    $files = @(Get-Item -LiteralPath $trackPath -ErrorAction SilentlyContinue)
                    if (Test-Path -LiteralPath $bank -PathType Container) {
                        $files += @(Get-ChildItem -LiteralPath $bank -File -Filter 'AKVR_Shadow_*.json' | Sort-Object Name | Select-Object -First 200)
                    }
                    $total = 0
                    foreach ($file in $files) {
                        if ($file.Length -gt 5000000 -or $total + $file.Length -gt 16000000) { continue }
                        $encodedTracks.Add([Convert]::ToBase64String([IO.File]::ReadAllBytes($file.FullName)))
                        $total += $file.Length
                    }
                }
                $html = $html.Replace('__AKVR_IMPORTED_TRACKS_B64__', ($encodedTracks -join '.'))
                Send $res 200 'text/html; charset=utf-8' $html
                continue
            }
            if ($req.HttpMethod -eq 'GET' -and $path -eq '/ak_anim_library.js') {
                $lib = Join-Path $here 'ak_anim_library.js'
                if (Test-Path -LiteralPath $lib -PathType Leaf) { Send $res 200 'text/javascript; charset=utf-8' ([IO.File]::ReadAllText($lib, $utf8)) }
                else { Send $res 404 'text/javascript; charset=utf-8' '// run Extract-AkAnimations.bat' }
                continue
            }
            if (-not $path.StartsWith('/api/')) { SendJson $res 404 @{ ok = $false; error = 'Not found' }; continue }
            if ($req.Headers['X-AKVR-Token'] -ne $token) { SendJson $res 403 @{ ok = $false; error = 'Bad token - reload the page' }; continue }
            $body = ''
            if ($req.HasEntityBody) {
                $reader = New-Object IO.StreamReader($req.InputStream, $utf8)
                $body = $reader.ReadToEnd()
                $reader.Close()
            }
            switch ("$($req.HttpMethod) $path") {
                'GET /api/status' { SendJson $res 200 (Get-Status) }
                'GET /api/glide-kick' {
                    $tunePath = Join-Path $script:GameRoot 'Binaries\Win64\akvr_combat_tuning.json'
                    $values = (Read-Text $tunePath) | ConvertFrom-Json
                    $kick = @{}
                    foreach ($prop in $values.PSObject.Properties) {
                        if ($prop.Name -like 'Kick*') { $kick[$prop.Name] = $prop.Value }
                    }
                    SendJson $res 200 @{ok=$true; values=$kick}
                }
                'POST /api/glide-kick' {
                    if (-not (Test-GameRoot $script:GameRoot)) { throw 'Select the game installation first.' }
                    $tunePath = Join-Path $script:GameRoot 'Binaries\Win64\akvr_combat_tuning.json'
                    $values = (Read-Text $tunePath) | ConvertFrom-Json
                    if ($null -eq $values) { throw 'Cannot read the installed combat tune.' }
                    foreach ($prop in ($body | ConvertFrom-Json).PSObject.Properties) {
                        if ($prop.Name -cnotmatch '^Kick((Approach|Standard|Steep|Drop)(Short|Right|Above)|PrepareRange|ImpactRange|HomingSpeed|ContactPhase|Timeline)$') { throw 'Unknown glide-kick setting.' }
                        $v = [double]$prop.Value
                        if ([double]::IsNaN($v) -or [double]::IsInfinity($v) -or ($v -lt 0 -and $prop.Name -notlike '*Right')) { throw 'Invalid glide-kick setting.' }
                        $values | Add-Member -NotePropertyName $prop.Name -NotePropertyValue $v -Force
                    }
                    Write-Atomic $tunePath ($values | ConvertTo-Json -Depth 12)
                    SendJson $res 200 @{ok=$true}
                }
                'GET /api/batman-clip' {
                    $name = $req.QueryString['name']
                    if ($name -cnotmatch '^CH_Btmn_[A-Za-z0-9_]{1,88}$') { throw 'Invalid Batman clip name' }
                    $bank = Join-Path $script:GameRoot 'Binaries\Win64\akvr_batman_gesture_clips'
                    $file = Get-Item -LiteralPath (Join-Path $bank ($name + '.json')) -ErrorAction SilentlyContinue
                    if (!$file -or $file.Length -gt 2000000) {
                        SendJson $res 404 @{ok=$false; error='Batman clip is missing from the installed animation bank.'}
                    } else {
                        Send $res 200 'application/json; charset=utf-8' (Read-Text $file.FullName)
                    }
                }
                'GET /api/installed-clips' {
                    $names = @(Get-ChildItem -LiteralPath (Get-InstalledBank) -File -Filter 'AKVR_Shadow_*.json' -ErrorAction SilentlyContinue |
                        ForEach-Object { if ($_.BaseName -cmatch '^AKVR_Shadow_[A-Za-z0-9_]{1,51}$') {$_.BaseName} })
                    SendJson $res 200 @{ok=$true; names=$names}
                }
                'GET /api/installed-clip' {
                    $name = $req.QueryString['name']
                    if ($name -cnotmatch '^AKVR_Shadow_[A-Za-z0-9_]{1,51}$') { throw 'Invalid clip name' }
                    $clip = Read-Text (Join-Path (Get-InstalledBank) ($name + '.json'))
                    if (!$clip -or $clip.Length -gt 16000000) { throw 'Installed animation is unavailable' }
                    Send $res 200 'application/json; charset=utf-8' $clip
                }
                'POST /api/install-research-clip' {
                    $name = ($body | ConvertFrom-Json).name
                    if ($name -isnot [string] -or $name -cnotmatch '^AKVR_Shadow_[A-Za-z0-9_]{1,51}$') { throw 'Invalid clip name' }
                    if (!(Test-GameRoot $GameRoot)) { throw 'Set the Knight game folder before adding a reaction.' }
                    $entry = Get-ResearchClips | Where-Object name -CEQ $name | Select-Object -First 1
                    if (!$entry.canAssign) { throw 'This clip is outside the supported Knight track limits.' }
                    $bank = Get-InstalledBank
                    $target = Join-Path $bank ($name + '.json')
                    if (!(Test-Path -LiteralPath $target -PathType Leaf)) {
                        [IO.Directory]::CreateDirectory($bank) | Out-Null
                        $temp = $target + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
                        try {
                            Prepare-ResearchClip $name $temp
                            try { [IO.File]::Move($temp,$target) }
                            catch [IO.IOException] {
                                if (!(Test-Path -LiteralPath $target -PathType Leaf)) { throw }
                            }
                        } finally {
                            if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force }
                        }
                    }
                    Send $res 200 'application/json; charset=utf-8' (Read-Text $target)
                }
                'GET /api/research-clips' { SendJson $res 200 @{ ok = $true; clips = @(Get-ResearchClips) } }
                'GET /api/research-clip' {
                    $name = $req.QueryString['name']
                    $entry = if ($name) { Get-ResearchClips | Where-Object name -CEQ $name | Select-Object -First 1 }
                    if (!$entry) {
                        SendJson $res 404 @{ ok = $false; error = 'Unknown research clip' }
                        continue
                    }
                    $file = Get-Item -LiteralPath (Join-Path $researchBank ($name + '.json')) -ErrorAction SilentlyContinue
                    if (!$file -or $file.Length -gt 10000000) {
                        SendJson $res 404 @{ ok = $false; error = 'Clip is missing or too large for the viewer' }
                        continue
                    }
                    $clip = if ($entry.canAssign) { Prepare-ResearchClip $name } else { Read-Text $file.FullName }
                    Send $res 200 'application/json; charset=utf-8' $clip
                }
                'GET /api/config' {
                    $text = Read-Text $repoJson
                    if (-not $text) { $text = '{"schemaVersion":1,"gestures":{}}' }
                    SendJson $res 200 @{ ok = $true; text = $text; status = (Get-Status) }
                }
                'POST /api/save' {
                    Assert-ReactionJson $body
                    Write-Atomic $repoJson $body
                    Write-Host "$(Get-Date -Format HH:mm:ss) saved $repoJson"
                    SendJson $res 200 @{ ok = $true; repoPath = $repoJson; status = (Get-Status) }
                }
                'POST /api/export' {
                    Assert-ReactionJson $body
                    if (-not (Test-GameRoot $GameRoot)) { throw "Game folder not found: $GameRoot (click the Game pill to set it)" }
                    Write-Atomic $repoJson $body
                    Write-Atomic (Get-GameJsonPath) $body
                    Write-Host "$(Get-Date -Format HH:mm:ss) exported to $(Get-GameJsonPath)"
                    SendJson $res 200 @{ ok = $true; repoPath = $repoJson; gamePath = (Get-GameJsonPath); status = (Get-Status) }
                }
                'POST /api/gameroot' {
                    $candidate = ($body | ConvertFrom-Json).gameRoot
                    if ($candidate) { $candidate = $candidate.Trim().Trim('"').TrimEnd('\') }
                    if ($candidate -match '\\Binaries\\Win64$') { $candidate = Split-Path -Parent (Split-Path -Parent $candidate) }
                    if (-not (Test-GameRoot $candidate)) { throw "BatmanAK.exe not found under $candidate\Binaries\Win64" }
                    $script:GameRoot = $candidate
                    [IO.File]::WriteAllText($settingsPath, (@{ gameRoot = $candidate } | ConvertTo-Json), $utf8)
                    SendJson $res 200 @{ ok = $true; status = (Get-Status) }
                }
                default { SendJson $res 404 @{ ok = $false; error = 'Unknown API' } }
            }
        } catch {
            try { SendJson $res 400 @{ ok = $false; error = $_.Exception.Message } } catch { }
        }
    }
} finally {
    $listener.Stop()
    $listener.Close()
}
