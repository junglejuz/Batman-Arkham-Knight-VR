param([string]$LoaderFixture, [string]$VrFixture)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\install\ModLoader.ps1')
$dir = Join-Path ([IO.Path]::GetTempPath()) ('AKVR installer test ' + [guid]::NewGuid())
New-Item -ItemType Directory -Path $dir | Out-Null
function Expect([string]$name) {
    $actual = Get-AkvrProxyName $dir
    if ($actual -ne $name) { throw "Expected $name, got $actual" }
}
function Expect-Rejection {
    $rejected = $false
    try { Get-AkvrProxyName $dir | Out-Null } catch { $rejected = $true }
    if (-not $rejected) { throw 'Expected loader collision rejection' }
}
function Loader-Bytes { [Convert]::ToBase64String([IO.File]::ReadAllBytes((Join-Path $dir 'dinput8.dll'))) }
try {
    Expect 'dinput8.dll'
    Copy-Item -LiteralPath $LoaderFixture -Destination (Join-Path $dir 'XINPUT9_1_0.dll')
    Expect-Rejection
    Remove-Item -LiteralPath (Join-Path $dir 'XINPUT9_1_0.dll')
    Copy-Item -LiteralPath $VrFixture -Destination (Join-Path $dir 'dinput8.dll')
    Expect 'dinput8.dll'
    Copy-Item -LiteralPath $LoaderFixture -Destination (Join-Path $dir 'dinput8.dll') -Force
    $before = Loader-Bytes
    Expect 'dinput8Hooked.dll'
    Copy-Item -LiteralPath $VrFixture -Destination (Join-Path $dir 'dinput8Hooked.dll')
    Expect 'dinput8Hooked.dll' # reinstall
    Copy-Item -LiteralPath $LoaderFixture -Destination (Join-Path $dir 'dinput8Hooked.dll') -Force
    Expect-Rejection # another mod already owns the chain
    Remove-Item -LiteralPath (Join-Path $dir 'dinput8Hooked.dll')
    Copy-Item -LiteralPath $VrFixture -Destination (Join-Path $dir 'version.dll')
    Expect-Rejection # duplicate VR proxy
    Remove-Item -LiteralPath (Join-Path $dir 'version.dll')
    if ((Loader-Bytes) -cne $before) { throw 'Loader changed' }
    Set-Content -LiteralPath (Join-Path $dir 'dinput8.dll') -Value 'AKVR IsUltimateASILoader' # not a PE
    Expect-Rejection
    if (Test-ModExport (Join-Path $dir 'dinput8.dll') 'IsUltimateASILoader') { throw 'Accepted fake marker' }
    Remove-Item -LiteralPath (Join-Path $dir 'dinput8.dll')
    Copy-Item -LiteralPath $VrFixture -Destination (Join-Path $dir 'dinput8Hooked.dll')
    Expect-Rejection # orphaned alias
    Write-Host 'PASS: clean/direct/ASI/reinstall layouts, collisions, exact PE exports, loader preserved.'
} finally {
    # A GUID-named directory created by this test, within the system temp directory.
    $resolved = [IO.Path]::GetFullPath($dir)
    if (-not $resolved.StartsWith([IO.Path]::GetFullPath([IO.Path]::GetTempPath()), [StringComparison]::OrdinalIgnoreCase)) { throw 'Unexpected test directory' }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
