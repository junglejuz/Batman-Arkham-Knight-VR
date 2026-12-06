param([string]$UalFixture = '', [string]$BuildRoot)
$ErrorActionPreference = 'Stop'
$source = Split-Path -Parent $PSScriptRoot
if (!$BuildRoot) { $BuildRoot = Join-Path $source '..\builds\current' }
$BuildRoot = [IO.Path]::GetFullPath($BuildRoot)
$runtimeBuild = Join-Path $BuildRoot 'runtime'
$testBuild = Join-Path $BuildRoot 'tests'
$managedBuild = Join-Path $BuildRoot 'managed'
$steps = [System.Collections.Generic.List[object]]::new()
function Invoke-Check {
    param([string[]]$Arguments)
    & rtk proxy @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Validation failed: $($Arguments -join ' ') (exit $LASTEXITCODE)" }
    $steps.Add(@{ command = $Arguments; exitCode = 0 })
}
Invoke-Check -Arguments @('cmake','-S',$source,'-B',$runtimeBuild,'-G','Visual Studio 18 2026','-A','x64','-DAKVR_GAME_DIR=','-DAKVR_PROXY=dinput8')
Invoke-Check -Arguments @('cmake','--build',$runtimeBuild,'--config','Release','--target','akvr','simulated_openxr_host','input_pose_viewer','-j','8')
$openXrIncludes = Join-Path $runtimeBuild '_deps/openxr/include'
$testArguments = @('cmake','-S',(Join-Path $source 'tests'),'-B',$testBuild,'-G','Visual Studio 18 2026','-A','x64',"-DAKVR_OPENXR_INCLUDE=$openXrIncludes")
if ($UalFixture) { $testArguments += "-DAKVR_TEST_UAL=$UalFixture" }
Invoke-Check -Arguments $testArguments
Invoke-Check -Arguments @('cmake','--build',$testBuild,'--config','Release','-j','8')
Invoke-Check -Arguments @('ctest','--test-dir',$testBuild,'-C','Release','--output-on-failure')
Invoke-Check -Arguments @('dotnet','run','--project',(Join-Path $source 'tests/roomscale_helper/roomscale_helper.csproj'),'-c','Release','--artifacts-path',$managedBuild)
Invoke-Check -Arguments @('dotnet','run','--project',(Join-Path $source 'tests/direct_head/direct_head.csproj'),'-c','Release','--artifacts-path',$managedBuild)
Invoke-Check -Arguments @('ctest','--test-dir',$runtimeBuild,'-C','Release','-R','simulated_openxr_loader_lifecycle','--output-on-failure')
$python = (& rtk proxy python -c 'import sys; print(sys.executable)').Trim()
if ($LASTEXITCODE -ne 0) { throw 'Python is required for isolated simulation' }
Invoke-Check -Arguments @($python,(Join-Path $source 'tests/run_simulated_openxr.py'),(Join-Path $runtimeBuild 'Release/simulated_openxr_host.exe'),
    (Join-Path $runtimeBuild 'Release/akvr_simulated_runtime.dll'),(Join-Path $runtimeBuild 'sim-runtime/Release/runtime.json'),'--trace')
$trace = Join-Path $runtimeBuild 'sim-runtime/Release/simulated-input.aktrace'
$viewer = Join-Path $runtimeBuild 'Release/input_pose_viewer.exe'
# Capture exit codes from GUI executables without opening a visible window.
Invoke-Check -Arguments @($python,'-c','import subprocess,sys; raise SystemExit(subprocess.run(sys.argv[1:],timeout=15).returncode)',$viewer,'--self-test',$trace)
Invoke-Check -Arguments @($python,'-c','import subprocess,sys; raise SystemExit(subprocess.run(sys.argv[1:],timeout=15).returncode)',$viewer,'--render',$trace,(Join-Path $runtimeBuild 'input-lab-preview.bmp'),'100')
$revisions = @{}
foreach ($entry in @(@('runtime',$source),@('openxr',(Join-Path $source '../references/OpenXR-SDK-Source')),
    @('minhook',(Join-Path $source '../references/minhook')),@('imgui',(Join-Path $source '../references/imgui')),
    @('openvr',(Join-Path $source '../references/openvr')))) {
    $revision = & rtk proxy git -C $entry[1] rev-parse HEAD
    if ($LASTEXITCODE -ne 0) { throw "Cannot identify source revision: $($entry[0])" }
    $revisions[$entry[0]] = $revision.Trim()
}
$dirty = & rtk proxy git -C $source status --porcelain
if ($LASTEXITCODE -ne 0) { throw 'Cannot identify source state' }
$files = & rtk proxy git -C $source ls-files -co --exclude-standard
if ($LASTEXITCODE -ne 0) { throw 'Cannot fingerprint source files' }
$sourceHashes = @{}
$sha256 = [Security.Cryptography.SHA256]::Create()
foreach ($relative in ($files | Sort-Object -Unique)) {
    if ($relative -notmatch '\.(cpp|h|hpp|def|cs|py|ps1|md|txt|json)$') { continue }
    $filePath = Join-Path $source $relative
    if (Test-Path -LiteralPath $filePath -PathType Leaf) {
        $hash = $sha256.ComputeHash([IO.File]::ReadAllBytes($filePath))
        $sourceHashes[$relative] = [BitConverter]::ToString($hash).Replace('-','').ToLowerInvariant()
    }
}
$sha256.Dispose()
$report = @{ validatedAtUtc = [DateTime]::UtcNow.ToString('o'); configuration = 'Release x64'; deployment = $false;
    revisions = $revisions; localChanges = @($dirty); steps = $steps; source = $source; headsetVerified = $false;
    trace = $trace; viewer = $viewer; sourceFileSha256 = $sourceHashes;
    compiler = 'Visual Studio 18 2026 (see CMakeCache.txt and build output)' }
$reportPath = Join-Path $runtimeBuild 'input-validation.json'
$report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $reportPath -Encoding UTF8
Write-Host "Input validation passed. Report: $reportPath"
Write-Host "Desktop viewer: $(Join-Path $runtimeBuild 'Open-Input-Lab-Release.cmd')"
