# Unattended Underworld dynamic-light GPU stress test (N = 2^4 .. 2^10 = 16 .. 1024).
# Launches tModLoader with RC_AUTOTEST=1 + RC_STRESS_TEST=1, waits for stress_table.txt,
# prints the formatted benchmark table directly to stdout, and cleanly closes the game.
#
# Examples:
#   .\tools\stress_test.ps1
#   .\tools\stress_test.ps1 -ConeStep 1
#   .\tools\stress_test.ps1 -BilinearFix 0

[CmdletBinding()]
param(
    [string]$TmlDir   = 'D:\Steam\steamapps\common\tModLoader',
    [string]$DumpRoot = "$env:USERPROFILE\Documents\My Games\Terraria\tModLoader\radiance_rts",
    [int]$TimeoutSec  = 240,
    [string]$World    = '',
    [string]$ConeStep = '',      # '0' or '1' (empty = default)
    [string]$BilinearFix = '',   # '0' or '1' (empty = default)
    [string]$ConeEmit = '',      # '0' or '1' (empty = default)
    [string]$AdaptBilin = '',    # '0' or '1' (empty = default)
    [string]$Bary3 = '',         # '0' or '1' (empty = default)
    [string]$SdfTube = '',       # '0' or '1' (empty = default)
    [string]$PerfTier = '',      # '0'=Quality, '1'=Balanced, '2'=Speed, '3'=UltraSpeed
    [string]$Precision = '',     # '1','2','3','4','5','7','8'
    [string]$Interval = '',      # e.g. '1.0', '2.0'
    [string]$SkyTaps = '',       # '1'..'3'
    [string]$MarchCap = '',      # '0.1'..'1.0'
    [string]$Subpixel = '',      # '0' or '1'
    [string]$RefRaymarch = '',   # e.g. '1024' = offline non-RC 1024-spp ray-marching ground truth
    [switch]$SingleLight,        # pitch-black empty sky with 1 single point light (GI integral test)
    [string]$PngDir = ''         # optional directory to dump per-stage final PNGs for GT diff
)

$ErrorActionPreference = 'Stop'
$exe = Join-Path $TmlDir 'start-tModLoader.bat'
if (-not (Test-Path $exe)) { throw "launcher not found: $exe" }

function Get-RunningTml {
    @(Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -like '*tModLoader*' })
}
$existing = Get-RunningTml
if ($existing.Count -gt 0) {
    $ids = ($existing | ForEach-Object { $_.ProcessId }) -join ', '
    throw "A tModLoader instance is already running (pid $ids). Close it first so GPU timings are clean."
}

# --- environment isolation -------------------------------------------------------------
# RC_BENCH_* left behind by bench_path.ps1 would turn this into a path replay; restore every
# variable this script touches when it exits (success, timeout or terminating error).
$savedEnv = @{}
function Save-TestEnv([string]$name) {
    if (-not $script:savedEnv.ContainsKey($name)) {
        $script:savedEnv[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
    }
}
function Set-TestEnv([string]$name, [string]$value) {
    Save-TestEnv $name
    Set-Item "Env:$name" $value
}
function Clear-TestEnv([string]$name) {
    Save-TestEnv $name
    Remove-Item "Env:$name" -ErrorAction SilentlyContinue
}
function Restore-TestEnv {
    foreach ($name in $script:savedEnv.Keys) {
        $old = $script:savedEnv[$name]
        if ($null -eq $old) { Remove-Item "Env:$name" -ErrorAction SilentlyContinue }
        else { Set-Item "Env:$name" $old }
    }
}

foreach ($v in @('RC_BENCH_PATH', 'RC_BENCH_OUT', 'RC_BENCH_AB',
                 'RC_SHOWCASE_TOUR', 'RC_SHOWCASE_SPOTS',
                 'RC_AUTOTEST_MOONLORD', 'RC_AUTOTEST_NIGHT', 'RC_AUTOTEST_PAN',
                 'RC_AUTOTEST_WATER')) {
    Clear-TestEnv $v
}

function Get-Descendants([int]$pid0) {
    $all = @(Get-CimInstance Win32_Process -Property ProcessId, ParentProcessId -ErrorAction SilentlyContinue)
    $byParent = @{}
    foreach ($p in $all) {
        if (-not $byParent.ContainsKey([int]$p.ParentProcessId)) { $byParent[[int]$p.ParentProcessId] = @() }
        $byParent[[int]$p.ParentProcessId] += [int]$p.ProcessId
    }
    $out = New-Object System.Collections.Generic.List[int]
    $queue = New-Object System.Collections.Generic.Queue[int]
    $queue.Enqueue($pid0)
    while ($queue.Count -gt 0) {
        $cur = $queue.Dequeue()
        if ($byParent.ContainsKey($cur)) {
            foreach ($c in $byParent[$cur]) { $out.Add($c); $queue.Enqueue($c) }
        }
    }
    return $out
}

function Stop-Tree([int]$pid0) {
    $kids = @(Get-Descendants $pid0)
    [array]::Reverse($kids)
    foreach ($p in $kids) {
        Stop-Process -Id $p -Force -ErrorAction SilentlyContinue
    }
    Stop-Process -Id $pid0 -Force -ErrorAction SilentlyContinue
}

$tablePath = Join-Path $DumpRoot 'stress_table.txt'
$startedAt = Get-Date
$rootPid = 0
$ok = $false

try {
    Set-TestEnv 'RC_AUTOTEST' '1'
    if ($SingleLight) {
        Set-TestEnv 'RC_SINGLE_LIGHT_TEST' '1'
        Clear-TestEnv 'RC_STRESS_TEST'
        Clear-TestEnv 'RC_AUTOTEST_UNDERWORLD'
    } else {
        Set-TestEnv 'RC_STRESS_TEST' '1'
        Set-TestEnv 'RC_AUTOTEST_UNDERWORLD' '1'
        Clear-TestEnv 'RC_SINGLE_LIGHT_TEST'
    }
    Set-TestEnv 'RC_AUTOTEST_DRIVE' '0'
    Clear-TestEnv 'RC_AUTOTEST_PANEL'
    if (-not [string]::IsNullOrWhiteSpace($World)) { Set-TestEnv 'RCTML_AUTOTEST_WORLD' $World }
    if ($ConeStep -ne '')    { Set-TestEnv 'RC_ADAPTIVE_CONESTEP' $ConeStep } else { Clear-TestEnv 'RC_ADAPTIVE_CONESTEP' }
    if ($BilinearFix -ne '') { Set-TestEnv 'RC_BILINEAR' $BilinearFix }       else { Clear-TestEnv 'RC_BILINEAR' }
    if ($ConeEmit -ne '')    { Set-TestEnv 'RC_CONE_EMIT' $ConeEmit }         else { Clear-TestEnv 'RC_CONE_EMIT' }
    if ($AdaptBilin -ne '')  { Set-TestEnv 'RC_ADAPTIVE_BILIN' $AdaptBilin }  else { Clear-TestEnv 'RC_ADAPTIVE_BILIN' }
    if ($Bary3 -ne '')       { Set-TestEnv 'RC_BARY3' $Bary3 }                else { Clear-TestEnv 'RC_BARY3' }
    if ($SdfTube -ne '')     { Set-TestEnv 'RC_SDF_TUBE' $SdfTube }           else { Clear-TestEnv 'RC_SDF_TUBE' }
    if ($PerfTier -ne '')    { Set-TestEnv 'RC_PERF_TIER' $PerfTier }         else { Clear-TestEnv 'RC_PERF_TIER' }
    if ($Precision -ne '')   { Set-TestEnv 'RC_PRECISION' $Precision }        else { Clear-TestEnv 'RC_PRECISION' }
    if ($Interval -ne '')    { Set-TestEnv 'RC_INTERVAL' $Interval }          else { Clear-TestEnv 'RC_INTERVAL' }
    if ($SkyTaps -ne '')     { Set-TestEnv 'RC_SKYTAPS' $SkyTaps }            else { Clear-TestEnv 'RC_SKYTAPS' }
    if ($MarchCap -ne '')    { Set-TestEnv 'RC_MARCHCAP' $MarchCap }          else { Clear-TestEnv 'RC_MARCHCAP' }
    if ($Subpixel -ne '')    { Set-TestEnv 'RC_SUBPIXEL' $Subpixel }          else { Clear-TestEnv 'RC_SUBPIXEL' }
    if ($RefRaymarch -ne '') { Set-TestEnv 'RC_REF_RAYMARCH' $RefRaymarch }   else { Clear-TestEnv 'RC_REF_RAYMARCH' }
    if ($PngDir -ne '')      { Set-TestEnv 'RC_STRESS_PNG_DIR' $PngDir }      else { Clear-TestEnv 'RC_STRESS_PNG_DIR' }

    $localDotnet = Join-Path $TmlDir 'dotnet\dotnet.exe'
    $tmodDll     = Join-Path $TmlDir 'tModLoader.dll'
    if ((Test-Path $localDotnet) -and (Test-Path $tmodDll)) {
        Set-TestEnv 'DOTNET_ROLL_FORWARD' 'Disable'
        $nativeWin = Join-Path $TmlDir 'Libraries\Native\Windows'
        if (Test-Path $nativeWin) { Set-TestEnv 'PATH' "$nativeWin;$env:PATH" }
        Write-Host ("launching tModLoader stress test at {0:HH:mm:ss} (coneStep='{1}' fix='{2}' cone='{3}' adaptBilin='{4}')" -f $startedAt, $ConeStep, $BilinearFix, $ConeEmit, $AdaptBilin)
        $shell = Start-Process -FilePath $localDotnet -ArgumentList 'tModLoader.dll' -WorkingDirectory $TmlDir -PassThru
    } else {
        $shell = Start-Process -FilePath 'cmd.exe' -ArgumentList '/c', "`"$exe`"" -WorkingDirectory $TmlDir -PassThru
    }
    $rootPid = $shell.Id

    $deadline = $startedAt.AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
        if ((Test-Path $tablePath) -and (Get-Item $tablePath).LastWriteTime -gt $startedAt) {
            Start-Sleep -Milliseconds 500
            $ok = $true
            break
        }
        if ($shell.HasExited) { break }
    }
} finally {
    if ($rootPid -gt 0) {
        try { Stop-Tree $rootPid } catch { }
    }
    Restore-TestEnv
}

if (-not $ok) {
    throw "Stress test timed out or exited before $tablePath was written."
}

Write-Host ""
Get-Content $tablePath -Encoding UTF8