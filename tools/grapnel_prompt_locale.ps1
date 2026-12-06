function New-GrapnelPromptLocale([string]$Source, [string]$Destination) {
    $bytes = [IO.File]::ReadAllBytes($Source)
    if ($bytes.Length -lt 2 -or $bytes[0] -ne 0xFF -or $bytes[1] -ne 0xFE) {
        throw "Expected UTF-16 LE localization with BOM at $Source"
    }
    $encoding = [Text.UnicodeEncoding]::new($false, $true, $true)
    $text = $encoding.GetString($bytes, 2, $bytes.Length - 2)
    $hud = [regex]::Match($text, '(?im)^\[HUD\][\t ]*\r?\n(?<body>[^\r\n]*(?:\r?\n(?!\[)[^\r\n]*)*)')
    $anchor = [regex]::Match($hud.Groups['body'].Value, '(?m)^GrapplePromptPad=\{pUseGrapple\}(\r?\n)')
    if (-not $anchor.Success) { throw "Stock Grapnel pad localization not found at $Source" }

    $additions = foreach ($button in 'A', 'B', 'X', 'Y') {
        $name = "AkvrGrapnelPad$button"
        $line = "$name={pUI_$button}"
        $existing = [regex]::Matches($hud.Groups['body'].Value, "(?im)^$name=[^\r\n]*")
        if ($existing.Count -eq 0) { $line + $anchor.Groups[1].Value }
        elseif ($existing.Count -ne 1 -or $existing[0].Value -cne $line) {
            throw "Conflicting $name localization at $Source"
        }
    }
    $index = $hud.Groups['body'].Index + $anchor.Index + $anchor.Length
    [IO.File]::WriteAllText($Destination, $text.Insert($index, ($additions -join '')), $encoding)
}
