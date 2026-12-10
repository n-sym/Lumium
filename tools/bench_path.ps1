# Automated deterministic path benchmark runner with live CPU/GPU clock & utilization telemetry.
#
# Replays a path recorded in-game (via F6 -> Perf & Debug -> [Bench] -> [Record]) under
# tModLoader headlessly using RC_AUTOTEST=1 + RC_BENCH_PATH=<slot>, samples CPU & GPU
# clocks/utilization/power/temp at ~1 Hz into hw_telemetry_*.csv, waits for bench_done.txt,
# kills the exact process tree we launched, and prints per-pass FPS + hardware summary tables.
#
# bench_done.txt is authoritative: STATUS=FAIL or a missing/invalid result line is an error
# (exit 1), never a warning followed by exit 0.
#
# Examples:
#   powershell -ExecutionPolicy Bypass -File tools\bench_path.ps1 -Path slot1
#   powershell -ExecutionPolicy Bypass -File tools\bench_path.ps1 -Path slot1 -AB
#   powershell -ExecutionPolicy Bypass -File tools\bench_path.ps1 -Path slot1 -RtMode 2 -World Aegis8

[CmdletBinding()]
param(
    [string]$Path = 'slot1',
    [switch]$AB,
    [ValidateSet(-1, 0, 1, 2)]
    [int]$RtMode = -1,
    [string]$World = '',
    [string]$TmlDir = 'D:\Steam\steamapps\common\tModLoader',
    [string]$DumpRoot = "$env:USERPROFILE\Documents\My Games\Terraria\tModLoader\radiance_rts",
    [int]$TimeoutSec = 300
)

$ErrorActionPreference = 'Stop'

# Resolve and verify recorded path CSV exists before launching the game
$pathsDir = Join-Path $DumpRoot 'paths'
if ([System.IO.Path]::IsPathRooted($Path)) {
    $csvPath = $Path
} else {
    $fileName = if ($Path.EndsWith('.csv', [System.StringComparison]::OrdinalIgnoreCase)) { $Path } else { "$Path.csv" }
    $csvPath = Join-Path $pathsDir $fileName
}
if (-not (Test-Path $csvPath)) {
    throw "Recorded path not found: $csvPath`nRecord a path in-game first via F6 -> Perf & Debug -> [Bench] -> [Record]."
}

# Ensure no other tModLoader instance is running (two GPU instances ruin timings)
function Get-RunningTml {
    @(Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -like '*tModLoader*' })
}
$existing = Get-RunningTml
if ($existing.Count -gt 0) {
    $ids = ($existing | ForEach-Object { $_.ProcessId }) -join ', '
    throw "A tModLoader instance is already running (pid $ids). Close the game first so timings are accurate."
}

$benchOut = Join-Path $DumpRoot 'bench'
New-Item -ItemType Directory -Path $benchOut -Force | Out-Null
$marker = Join-Path $benchOut 'bench_done.txt'
if (Test-Path $marker) { Remove-Item $marker -Force }

# --- environment isolation -------------------------------------------------------------
# A stale RC_BENCH_* / stress / showcase variable from another harness silently changes what
# this run does. Clear cross-tool leftovers up front and restore everything in finally.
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

$crossToolVars = @(
    'RC_BENCH_PATH', 'RC_BENCH_OUT', 'RC_BENCH_AB',
    'RC_STRESS_TEST', 'RC_SINGLE_LIGHT_TEST', 'RC_STRESS_PNG_DIR',
    'RC_SHOWCASE_TOUR', 'RC_SHOWCASE_SPOTS',
    'RC_AUTOTEST_UNDERWORLD', 'RC_AUTOTEST_WATER', 'RC_AUTOTEST_NIGHT',
    'RC_AUTOTEST_MOONLORD', 'RC_AUTOTEST_PAN'
)
foreach ($v in $crossToolVars) { Clear-TestEnv $v }

$startedAt = Get-Date
$runTag = $startedAt.ToString('yyyyMMdd_HHmmss')
$hwCsv = Join-Path $benchOut "hw_telemetry_${runTag}.csv"

# Hardware info header
$hasNvSmi = $null -ne (Get-Command nvidia-smi -ErrorAction SilentlyContinue)
$gpuName = if ($hasNvSmi) { (nvidia-smi --query-gpu=name --format=csv,noheader 2>$null | Select-Object -First 1).Trim() } else { 'Unknown' }
$cpuObj = Get-CimInstance Win32_Processor -ErrorAction SilentlyContinue | Select-Object -First 1
$cpuName = if ($cpuObj) { $cpuObj.Name.Trim() } else { 'Unknown' }
$cpuBaseMhz = if ($cpuObj -and $cpuObj.MaxClockSpeed -gt 0) { [double]$cpuObj.MaxClockSpeed } else { 2200.0 }

$localDotnet = Join-Path $TmlDir 'dotnet\dotnet.exe'
$tmodDll     = Join-Path $TmlDir 'tModLoader.dll'
if (-not ((Test-Path $localDotnet) -and (Test-Path $tmodDll))) {
    throw "tModLoader runtime not found under $TmlDir"
}

$rootPid = 0
$hwSamples = New-Object System.Collections.Generic.List[object]
$cpuCat = $null
$totUtilCtr = $null
$totPerfCtr = $null
$totFreqCtr = $null
$coreUtilCtrs = @()
$corePerfCtrs = @()

function Get-Descendants([int]$pid0) {
    $all = @(Get-CimInstance Win32_Process -Property ProcessId, ParentProcessId -ErrorAction SilentlyContinue)
    $byParent = @{}
    foreach ($p in $all) {
        if (-not $byParent.ContainsKey([int]$p.ParentProcessId)) { $byParent[[int]$p.ParentProcessId] = @() }
        $byParent[[int]$p.ParentProcessId] += [int]$p.ProcessId
    }
    $out = New-Object System.Collections.Generic.List[int]
    $q = New-Object System.Collections.Generic.Queue[int]
    $q.Enqueue($pid0)
    while ($q.Count -gt 0) {
        $cur = $q.Dequeue()
        if ($byParent.ContainsKey($cur)) {
            foreach ($c in $byParent[$cur]) { $out.Add($c); $q.Enqueue($c) }
        }
    }
    return $out
}

function Stop-Tree([int]$pid0) {
    $kids = @(Get-Descendants $pid0)
    [array]::Reverse($kids)
    foreach ($p in $kids) { Stop-Process -Id $p -Force -ErrorAction SilentlyContinue }
    Stop-Process -Id $pid0 -Force -ErrorAction SilentlyContinue
}

function Sample-Hardware {
    $ts = Get-Date
    $cpuTotUtil = 0.0; $cpuMaxUtil = 0.0; $cpuAvgMhz = 0.0; $cpuMaxMhz = 0.0
    try {
        $baseF = if ($totFreqCtr) { $v = [double]$totFreqCtr.NextValue(); if ($v -gt 100) { $v } else { $cpuBaseMhz } } else { $cpuBaseMhz }
        if ($totUtilCtr) { $cpuTotUtil = [Math]::Min(100.0, [Math]::Max(0.0, [double]$totUtilCtr.NextValue())) }
        if ($totPerfCtr) { $cpuAvgMhz = $baseF * ([double]$totPerfCtr.NextValue()) / 100.0 }
        foreach ($cu in $coreUtilCtrs) {
            $u = [double]$cu.NextValue()
            if ($u -gt $cpuMaxUtil) { $cpuMaxUtil = $u }
        }
        $cpuMaxUtil = [Math]::Min(100.0, $cpuMaxUtil)
        foreach ($cp in $corePerfCtrs) {
            $f = $baseF * ([double]$cp.NextValue()) / 100.0
            if ($f -gt $cpuMaxMhz) { $cpuMaxMhz = $f }
        }
    } catch { }

    $gpuUtil = 0.0; $gpuMemUtil = 0.0; $gpuMhz = 0.0; $gpuMemMhz = 0.0; $gpuTemp = 0.0; $gpuPower = 0.0
    if ($hasNvSmi) {
        try {
            $nvOut = (& nvidia-smi --query-gpu=utilization.gpu,utilization.memory,clocks.current.graphics,clocks.current.memory,temperature.gpu,power.draw --format=csv,noheader,nounits 2>$null | Select-Object -First 1)
            if ($nvOut) {
                $p = $nvOut.Split(',')
                if ($p.Count -ge 6) {
                    $inv = [System.Globalization.CultureInfo]::InvariantCulture
                    [void][double]::TryParse($p[0].Trim(), [System.Globalization.NumberStyles]::Float, $inv, [ref]$gpuUtil)
                    [void][double]::TryParse($p[1].Trim(), [System.Globalization.NumberStyles]::Float, $inv, [ref]$gpuMemUtil)
                    [void][double]::TryParse($p[2].Trim(), [System.Globalization.NumberStyles]::Float, $inv, [ref]$gpuMhz)
                    [void][double]::TryParse($p[3].Trim(), [System.Globalization.NumberStyles]::Float, $inv, [ref]$gpuMemMhz)
                    [void][double]::TryParse($p[4].Trim(), [System.Globalization.NumberStyles]::Float, $inv, [ref]$gpuTemp)
                    [void][double]::TryParse($p[5].Trim(), [System.Globalization.NumberStyles]::Float, $inv, [ref]$gpuPower)
                }
            }
        } catch { }
    }

    $hwSamples.Add([pscustomobject]@{
        Time       = $ts
        CpuTotPct  = $cpuTotUtil
        CpuMaxPct  = $cpuMaxUtil
        CpuAvgMhz  = $cpuAvgMhz
        CpuMaxMhz  = $cpuMaxMhz
        GpuUtilPct = $gpuUtil
        GpuMemPct  = $gpuMemUtil
        GpuMhz     = $gpuMhz
        GpuMemMhz  = $gpuMemMhz
        GpuTempC   = $gpuTemp
        GpuPowerW  = $gpuPower
    })
}

$ok = $false
try {
    Set-TestEnv 'RC_AUTOTEST' '1'
    Set-TestEnv 'RC_BENCH_PATH' $csvPath
    Set-TestEnv 'RC_BENCH_OUT' $benchOut
    if ($AB) { Set-TestEnv 'RC_BENCH_AB' '1' } else { Clear-TestEnv 'RC_BENCH_AB' }
    if ($RtMode -ge 0) { Set-TestEnv 'RC_RT_MODE' "$RtMode" } else { Clear-TestEnv 'RC_RT_MODE' }
    if (-not [string]::IsNullOrWhiteSpace($World)) { Set-TestEnv 'RCTML_AUTOTEST_WORLD' $World } else { Clear-TestEnv 'RCTML_AUTOTEST_WORLD' }
    Clear-TestEnv 'RC_AUTOTEST_DRIVE'
    Clear-TestEnv 'RC_AUTOTEST_PANEL'

    Set-TestEnv 'DOTNET_ROLL_FORWARD' 'Disable'
    $nativeWin = Join-Path $TmlDir 'Libraries\Native\Windows'
    if (Test-Path $nativeWin) { Set-TestEnv 'PATH' "$nativeWin;$env:PATH" }

    Write-Host ("Launching path benchmark '{0}' (AB={1}, RtMode={2}) at {3:HH:mm:ss}" -f $Path, $AB.IsPresent, $RtMode, $startedAt)
    Write-Host ("  CPU: {0}  |  GPU: {1}" -f $cpuName, $gpuName)
    $proc = Start-Process -FilePath $localDotnet -ArgumentList 'tModLoader.dll' -WorkingDirectory $TmlDir -PassThru
    $rootPid = $proc.Id

    # Persistent PerformanceCounter objects (low overhead, avoids spawning Get-Counter every tick)
    try {
        $cpuCat = New-Object System.Diagnostics.PerformanceCounterCategory('Processor Information')
        $instances = $cpuCat.GetInstanceNames()
        if ($instances -contains '_Total') {
            $totUtilCtr = New-Object System.Diagnostics.PerformanceCounter('Processor Information', '% Processor Utility', '_Total')
            $totPerfCtr = New-Object System.Diagnostics.PerformanceCounter('Processor Information', '% Processor Performance', '_Total')
            $totFreqCtr = New-Object System.Diagnostics.PerformanceCounter('Processor Information', 'Processor Frequency', '_Total')
            [void]$totUtilCtr.NextValue(); [void]$totPerfCtr.NextValue(); [void]$totFreqCtr.NextValue()
        }
        foreach ($inst in $instances) {
            if ($inst -like '*_Total*') { continue }
            $cu = New-Object System.Diagnostics.PerformanceCounter('Processor Information', '% Processor Utility', $inst)
            $cp = New-Object System.Diagnostics.PerformanceCounter('Processor Information', '% Processor Performance', $inst)
            [void]$cu.NextValue(); [void]$cp.NextValue()
            $coreUtilCtrs += $cu
            $corePerfCtrs += $cp
        }
    } catch {
        Write-Warning "CPU PerformanceCounter init failed: $_"
    }

    $deadline = $startedAt.AddSeconds($TimeoutSec)
    $nextHwAt = (Get-Date).AddSeconds(1)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 350
        if ((Get-Date) -ge $nextHwAt) {
            Sample-Hardware
            $nextHwAt = (Get-Date).AddSeconds(1)
        }
        if ((Test-Path $marker) -and (Get-Item $marker).LastWriteTime -gt $startedAt) {
            Start-Sleep -Milliseconds 800
            $ok = $true
            break
        }
        if (((Get-Date) - $startedAt).TotalSeconds -gt 25) {
            $rootAlive = Get-Process -Id $rootPid -ErrorAction SilentlyContinue
            $alive = @(Get-Descendants $rootPid | Where-Object { Get-Process -Id $_ -ErrorAction SilentlyContinue })
            if (-not $rootAlive -and $alive.Count -eq 0) {
                Write-Warning 'tModLoader exited before finishing benchmark'
                break
            }
        }
    }
} finally {
    if ($rootPid -gt 0) {
        try { Stop-Tree $rootPid } catch { }
    }
    foreach ($c in @($totUtilCtr, $totPerfCtr, $totFreqCtr) + $coreUtilCtrs + $corePerfCtrs) {
        if ($c) { try { $c.Dispose() } catch { } }
    }
    Restore-TestEnv
}

# Save raw hardware telemetry CSV
if ($hwSamples.Count -gt 0) {
    $inv = [System.Globalization.CultureInfo]::InvariantCulture
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.AppendLine("# cpu=$cpuName")
    [void]$sb.AppendLine("# gpu=$gpuName")
    [void]$sb.AppendLine("timestamp,cpu_tot_pct,cpu_max_core_pct,cpu_avg_mhz,cpu_max_core_mhz,gpu_util_pct,gpu_mem_pct,gpu_mhz,gpu_mem_mhz,gpu_temp_c,gpu_power_w")
    foreach ($s in $hwSamples) {
        [void]$sb.AppendLine([string]::Format($inv,
            "{0},{1:F1},{2:F1},{3:F0},{4:F0},{5:F1},{6:F1},{7:F0},{8:F0},{9:F0},{10:F1}",
            $s.Time.ToString('yyyy-MM-ddTHH:mm:ss.fff', $inv),
            $s.CpuTotPct, $s.CpuMaxPct, $s.CpuAvgMhz, $s.CpuMaxMhz,
            $s.GpuUtilPct, $s.GpuMemPct, $s.GpuMhz, $s.GpuMemMhz, $s.GpuTempC, $s.GpuPowerW))
    }
    [System.IO.File]::WriteAllText($hwCsv, $sb.ToString())
}

$log = Join-Path $TmlDir 'tModLoader-Logs\client.log'
if (Test-Path $log) { Copy-Item $log (Join-Path $benchOut 'client.log') -Force }

if (-not $ok) {
    Write-Error "Benchmark did not complete within $TimeoutSec s (check $benchOut\client.log)" -ErrorAction Continue
    exit 1
}

$lines = @(Get-Content $marker)
$failStatus = @($lines | Where-Object { $_ -match '^\s*STATUS\s*=\s*FAIL\b' })
if ($failStatus.Count -gt 0) {
    $reason = @($lines | Where-Object { $_ -match '^\s*reason\s*=' } | Select-Object -First 1)
    Write-Error ("Benchmark reported STATUS=FAIL in $marker" +
                 $(if ($reason.Count -gt 0) { " ($($reason[0]))" } else { '' })) -ErrorAction Continue
    exit 1
}

function Summarize-HwSlice([string]$passName, [DateTime]$tStart, [DateTime]$tEnd) {
    $slice = @($hwSamples | Where-Object { $_.Time -ge $tStart -and $_.Time -le $tEnd })
    if ($slice.Count -eq 0) { return $null }
    $avg = { param($prop) ($slice | Measure-Object -Property $prop -Average).Average }
    $min = { param($prop) ($slice | Measure-Object -Property $prop -Minimum).Minimum }
    $max = { param($prop) ($slice | Measure-Object -Property $prop -Maximum).Maximum }
    return [pscustomobject]@{
        Pass      = $passName
        Samples   = $slice.Count
        GpuUtil   = ("{0:F1}%" -f (& $avg 'GpuUtilPct'))
        GpuMhz    = ("{0:F0} ({1:F0}-{2:F0})" -f (& $avg 'GpuMhz'), (& $min 'GpuMhz'), (& $max 'GpuMhz'))
        VramMhz   = ("{0:F0}" -f (& $avg 'GpuMemMhz'))
        GpuW      = ("{0:F1}W" -f (& $avg 'GpuPowerW'))
        GpuC      = ("{0:F0}C" -f (& $max 'GpuTempC'))
        CpuTot    = ("{0:F1}%" -f (& $avg 'CpuTotPct'))
        CpuMaxC   = ("{0:F1}%" -f (& $avg 'CpuMaxPct'))
        CpuAvgMhz = ("{0:F0}" -f (& $avg 'CpuAvgMhz'))
        CpuMaxMhz = ("{0:F0}" -f (& $avg 'CpuMaxMhz'))
    }
}

# Parse result lines. A marker without the expected pass(es), or with unparseable numbers,
# means the run did not actually measure anything - report and exit non-zero.
$rows = @()
$hwRows = @()
$badResults = @()
$inv = [System.Globalization.CultureInfo]::InvariantCulture
foreach ($line in $lines) {
    if ($line -match '^result\.([^=]+)=(.+)$') {
        $tag = $Matches[1]
        $kv = @{}
        foreach ($pair in $Matches[2].Split('|')) {
            $idx = $pair.IndexOf(':')
            if ($idx -gt 0) { $kv[$pair.Substring(0, $idx)] = $pair.Substring($idx + 1) }
        }
        $framesVal = 0
        $fpsVal = 0.0
        $framesOk = [int]::TryParse([string]$kv['frames'], [ref]$framesVal) -and $framesVal -gt 0
        $fpsOk = [double]::TryParse([string]$kv['avgFps'], [System.Globalization.NumberStyles]::Float, $inv, [ref]$fpsVal) -and $fpsVal -gt 0
        if (-not $framesOk -or -not $fpsOk) {
            $badResults += $tag
            continue
        }
        $row = [pscustomobject]@{
            Pass     = $tag
            Mode     = $kv['mode']
            Frames   = $kv['frames']
            AvgFPS   = $kv['avgFps']
            Low10    = $kv['low10Fps']
            Low1     = $kv['low1Fps']
            Low01    = $kv['low01Fps']
            FtP50    = $kv['ftP50']
            FtP99    = $kv['ftP99']
            RtP99    = $kv['rtP99']
            RtMax    = $kv['rtMax']
            GpuP99   = $kv['gpuP99']
            StutPct  = $kv['stutPct']
            DiagFile = $kv['file']
        }
        $rows += $row
        if ($kv.ContainsKey('start') -and $kv.ContainsKey('end')) {
            $t0 = [DateTime]::MinValue; $t1 = [DateTime]::MinValue
            if ([DateTime]::TryParse($kv['start'], $inv, [System.Globalization.DateTimeStyles]::None, [ref]$t0) -and
                [DateTime]::TryParse($kv['end'],   $inv, [System.Globalization.DateTimeStyles]::None, [ref]$t1)) {
                $hwSlice = Summarize-HwSlice $tag $t0 $t1
                if ($hwSlice) { $hwRows += $hwSlice }
            }
        }
    }
}

$expectedTags = if ($AB) { @('vanilla', 'incremental') } else { @('single') }
$missingTags = @()
foreach ($tag in $expectedTags) {
    if (-not ($rows | Where-Object { $_.Pass -eq $tag })) { $missingTags += $tag }
}
if ($badResults.Count -gt 0) {
    Write-Error ("bench_done.txt contains unparseable result line(s): " + ($badResults -join ', ')) -ErrorAction Continue
    exit 1
}
if ($missingTags.Count -gt 0) {
    Write-Error ("bench_done.txt has no valid result line for: " + ($missingTags -join ', ') +
                 " (expected " + ($expectedTags -join ', ') + ")") -ErrorAction Continue
    exit 1
}
if ($rows.Count -eq 0) {
    Write-Error "No result entries in $marker" -ErrorAction Continue
    exit 1
}

Write-Host ""
Write-Host "================ Path Benchmark Summary ================"
foreach ($line in $lines) {
    if ($line -match '^(path|ticks|screen|rc_cfg)=(.*)$') {
        Write-Host ("  {0,-8}: {1}" -f $Matches[1], $Matches[2])
    }
}
Write-Host ("  {0,-8}: {1}  |  {2}" -f 'hw', $cpuName, $gpuName)
Write-Host "--------------------------------------------------------"

$rows | Format-Table Pass, Mode, Frames, AvgFPS, Low10, Low1, Low01, FtP50, FtP99, RtP99, RtMax, GpuP99, StutPct -AutoSize
if ($hwRows.Count -gt 0) {
    Write-Host "---------------- Hardware Telemetry (Per Pass) ----------------"
    $hwRows | Format-Table Pass, Samples, GpuUtil, GpuMhz, VramMhz, GpuW, GpuC, CpuTot, CpuMaxC, CpuAvgMhz, CpuMaxMhz -AutoSize
}
foreach ($r in $rows) {
    if ($r.DiagFile) { Write-Host ("  [{0}] diag -> {1}" -f $r.Pass, $r.DiagFile) }
}
if (Test-Path $hwCsv) { Write-Host ("  [hw]      csv  -> {0}" -f $hwCsv) }