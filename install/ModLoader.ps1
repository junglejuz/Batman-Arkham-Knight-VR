# Inspect exports without executing a mod DLL. Only x64 PE DLLs are accepted.
function Test-ModExport([string]$Path, [string]$Export) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $false }
    try {
        $b = [IO.File]::ReadAllBytes($Path)
        if ($b.Length -lt 64 -or [BitConverter]::ToUInt16($b, 0) -ne 0x5a4d) { return $false }
        $pe = [BitConverter]::ToInt32($b, 0x3c)
        if ($pe -lt 0 -or $pe + 264 -gt $b.Length) { return $false }
        if ([BitConverter]::ToUInt32($b, $pe) -ne 0x4550 -or
            [BitConverter]::ToUInt16($b, $pe + 4) -ne 0x8664 -or
            [BitConverter]::ToUInt16($b, $pe + 24) -ne 0x20b -or
            -not ([BitConverter]::ToUInt16($b, $pe + 22) -band 0x2000)) { return $false }
        $sections = [BitConverter]::ToUInt16($b, $pe + 6)
        $table = $pe + 24 + [BitConverter]::ToUInt16($b, $pe + 20)
        function Convert-ModRva([uint32]$Rva) {
            for ($s = 0; $s -lt $sections; $s++) {
                $o = $table + 40 * $s
                $va = [BitConverter]::ToUInt32($b, $o + 12)
                $size = [BitConverter]::ToUInt32($b, $o + 16)
                if ($Rva -ge $va -and ([long]$Rva - $va) -lt $size) {
                    return [long][BitConverter]::ToUInt32($b, $o + 20) + $Rva - $va
                }
            }
            throw 'RVA outside file sections'
        }
        $rva = [BitConverter]::ToUInt32($b, $pe + 136)
        if (-not $rva) { return $false }
        $dir = Convert-ModRva $rva
        $count = [BitConverter]::ToUInt32($b, $dir + 24)
        $names = Convert-ModRva ([BitConverter]::ToUInt32($b, $dir + 32))
        if ($count -gt ($b.Length / 4)) { return $false }
        for ($i = 0; $i -lt $count; $i++) {
            $start = Convert-ModRva ([BitConverter]::ToUInt32($b, $names + 4 * $i))
            $end = $start
            while ($end -lt $b.Length -and $b[$end] -ne 0) { $end++ }
            if ($end -lt $b.Length -and [Text.Encoding]::ASCII.GetString($b, $start, $end - $start) -ceq $Export) { return $true }
        }
    } catch { return $false }
    return $false
}

function Get-AkvrProxyName([string]$GameDir) {
    $inputDll = Join-Path $GameDir 'dinput8.dll'
    $hookedDll = Join-Path $GameDir 'dinput8Hooked.dll'
    $xinputDll = Join-Path $GameDir 'XINPUT9_1_0.dll'
    if ((Test-Path -LiteralPath $xinputDll) -and -not (Test-ModExport $xinputDll 'akn_api_version')) {
        throw 'Another mod owns XINPUT9_1_0.dll, which AKVR needs for native stereo. Resolve that conflict before installing.'
    }
    if (Test-ModExport (Join-Path $GameDir 'version.dll') 'akvr_finalize_now') {
        throw 'An AKVR version.dll is installed. Remove that VR proxy before switching loaders.'
    }
    if (Test-ModExport $inputDll 'IsUltimateASILoader') {
        if ((Test-Path -LiteralPath $hookedDll) -and -not (Test-ModExport $hookedDll 'akvr_finalize_now')) {
            throw 'dinput8Hooked.dll belongs to another mod. Cannot replace that chain.'
        }
        return 'dinput8Hooked.dll'
    }
    if (Test-Path -LiteralPath $hookedDll) {
        throw 'dinput8Hooked.dll exists without Ultimate ASI Loader. Resolve this loader layout first.'
    }
    if ((Test-Path -LiteralPath $inputDll) -and -not (Test-ModExport $inputDll 'akvr_finalize_now')) {
        throw 'Another mod owns dinput8.dll. Install the x64 Ultimate ASI Loader supplied by BmSDK first; unknown loaders are never overwritten.'
    }
    return 'dinput8.dll'
}

function Get-ModHash([string]$Path) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash([IO.File]::ReadAllBytes($Path))) }
    finally { $sha.Dispose() }
}
