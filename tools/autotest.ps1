# End-to-end auto test run: launch tModLoader with the auto-dump harness, wait for the
# diagnostic sequence to hit disk, then kill exactly the process tree we started.
#
# Verification only - it writes dumps for tools/verify_dumps.py and does not change any
# rendering behaviour. The dumps land in <tModLoader>/radiance_rts/passes; the previous
# set is archived first so a stale image can never be mistaken for a fresh one.

[CmdletBinding()]
param(
    [string]$TmlDir   = 'D:\Steam\steamapps\common\tModLoader',
    [string]$DumpRoot = "$env:USERPROFILE\Documents\My Games\Terraria\tModLoader\radiance_rts",
    [int]$TimeoutSec  = 240,
    # RCTML_VERBOSE=1 for this run: every gated log line goes to disk at full rate.
    [switch]$VerboseLog,
    [string]$World = ''
)

$ErrorActionPreference = 'Stop'
$exe = Join-Path $TmlDir 'start-tModLoader.bat'
if (-not (Test-Path $exe)) { throw "launcher not found: $exe" }

# --- archive the previous dump set ------------------------------------------------------
$passes = Join-Path $DumpRoot 'passes'
$prev   = Join-Path $DumpRoot 'passes_prev'
if (Test-Path $passes) {
    if (Test-Path $prev) { Remove-Item $prev -Recurse -Force }
    Move-Item $passes $prev
    Write-Host "archived previous dumps -> $prev"
}

# --- make sure nothing of ours is already running ---------------------------------------
# tModLoader does NOT run as a process called "tModLoader": start-tModLoader.bat launches it
# as "dotnet <...>/tModLoader.dll". Checking the process NAME therefore missed a copy the
# user was playing, launched a second instance next to it, and produced a run at 2 fps whose
# allocation figures were garbage. Match the command line instead.
function Get-RunningTml {
    @(Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -like '*tModLoader*' })
}
$existing = Get-RunningTml
if ($existing.Count -gt 0) {
    $ids = ($existing | ForEach-Object { $_.ProcessId }) -join ', '
    throw ("a tModLoader instance is already running (pid $ids). Close the game first - two " +
           "instances share the GPU, the run drops to a few fps and every timing/allocation " +
           "number it reports is meaningless.")
}

# --- environment isolation -------------------------------------------------------------
# RC_BENCH_* / RC_STRESS_* / RC_SHOWCASE_* are shared by every harness in this repo.
# Leaving one behind changes the next run's behaviour (a stale RC_BENCH_PATH turns a plain
# autotest into a path replay), so clear cross-tool leftovers and restore everything this
# script touches in the finally block.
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

# Only variables owned by OTHER harnesses are cleared here. RC_AUTOTEST_WATER / _NIGHT /
# _MOONLORD / _PAN are this harness's own scene switches and must stay usable by the caller.
$crossToolVars = @(
    'RC_BENCH_PATH', 'RC_BENCH_OUT', 'RC_BENCH_AB',
    'RC_STRESS_TEST', 'RC_SINGLE_LIGHT_TEST', 'RC_STRESS_PNG_DIR',
    'RC_SHOWCASE_TOUR', 'RC_SHOWCASE_SPOTS',
    'RC_AUTOTEST_UNDERWORLD', 'RC_RT_MODE'
)
foreach ($v in $crossToolVars) { Clear-TestEnv $v }

$startedAt = Get-Date
$rootPid = 0
$killed = @()
$sawFirst = $false
$ok = $false

try {
    Set-TestEnv 'RC_AUTOTEST' '1'
    if ($VerboseLog) { Set-TestEnv 'RCTML_VERBOSE' '1'; Write-Host 'verbose logging ON (RCTML_VERBOSE=1)' } else { Write-Host 'verbose logging off (pass -VerboseLog for the full trace)' }
    if (-not [string]::IsNullOrWhiteSpace($World)) { Set-TestEnv 'RCTML_AUTOTEST_WORLD' $World }
    if ($env:RCTML_AUTOTEST_WORLD) { Write-Host "target world: $($env:RCTML_AUTOTEST_WORLD)" }
    Clear-TestEnv 'RC_AUTOTEST_DRIVE'
    Clear-TestEnv 'RC_AUTOTEST_PANEL'

    $localDotnet = Join-Path $TmlDir 'dotnet\dotnet.exe'
    $tmodDll     = Join-Path $TmlDir 'tModLoader.dll'
    if ((Test-Path $localDotnet) -and (Test-Path $tmodDll)) {
        Set-TestEnv 'DOTNET_ROLL_FORWARD' 'Disable'
        $nativeWin = Join-Path $TmlDir 'Libraries\Native\Windows'
        if (Test-Path $nativeWin) { Set-TestEnv 'PATH' "$nativeWin;$env:PATH" }
        Write-Host ("launching {0} tModLoader.dll at {1:HH:mm:ss}" -f $localDotnet, $startedAt)
        $shell = Start-Process -FilePath $localDotnet -ArgumentList 'tModLoader.dll' -WorkingDirectory $TmlDir -PassThru
    } else {
        Write-Host ("launching {0} at {1:HH:mm:ss}" -f $exe, $startedAt)
        $shell = Start-Process -FilePath 'cmd.exe' -ArgumentList '/c', "`"$exe`"" -WorkingDirectory $TmlDir -PassThru
    }
    $rootPid = $shell.Id
    Write-Host "launcher pid $rootPid"

function Get-Descendants([int]$pid0) {
    $all = @(Get-CimInstance Win32_Process -Property ProcessId, ParentProcessId, CreationDate -ErrorAction SilentlyContinue)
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
    # children first, parents last, so nothing is re-parented out of the tree mid-kill
    [array]::Reverse($kids)
    $killed = @()
    foreach ($p in $kids) {
        $proc = Get-Process -Id $p -ErrorAction SilentlyContinue
        if ($proc) { $killed += "$($proc.ProcessName)($p)"; Stop-Process -Id $p -Force -ErrorAction SilentlyContinue }
    }
    $root = Get-Process -Id $pid0 -ErrorAction SilentlyContinue
    if ($root) { $killed += "$($root.ProcessName)($pid0)"; Stop-Process -Id $pid0 -Force -ErrorAction SilentlyContinue }
    return $killed
}

# --- wait for the dump ----------------------------------------------------------------
# The harness writes a full pass set for seq00 and then in/out for seq01..seq11. Waiting
# on seq00 alone truncates the sequence mid-write (killing the game while a PNG is still
# being encoded leaves an unreadable file, which is indistinguishable from a render bug),
# so wait for the LAST frame and give it a moment to finish flushing.
$probe = Join-Path $passes 'seq00_merged.png'
$last  = Join-Path $passes 'seq11_out.png'
$deadline = $startedAt.AddSeconds($TimeoutSec)
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Milliseconds 500
    if (-not $sawFirst -and (Test-Path $probe)) {
        $probeItem = Get-Item $probe
        if ($probeItem.LastWriteTime -gt $startedAt) {
            $sawFirst = $true
            Write-Host 'first pass set landed, waiting for the sequence to finish'
        }
    }
    # seq00 is only the first 1/12th of the dump. The run is complete when the LAST frame
    # actually exists on disk and was written after this script started - never because
    # seq00 showed up, which is exactly the false success this used to report.
    if (Test-Path $last) {
        $lastItem = Get-Item $last
        if ($lastItem.LastWriteTime -gt $startedAt -and $lastItem.Length -gt 0) {
            $ok = $true
            Start-Sleep -Milliseconds 1500
            $lastItem = Get-Item $last -ErrorAction SilentlyContinue
            if (-not $lastItem -or $lastItem.Length -le 0) { $ok = $false }
            break
        }
    }
    # The launcher (cmd) exits as soon as the game starts and tModLoader itself runs as
    # "dotnet", so neither the launcher's liveness nor the process name proves anything.
    # Only give up once the whole process tree we spawned is gone.
    if (((Get-Date) - $startedAt).TotalSeconds -gt 30) {
        $rootAlive = Get-Process -Id $rootPid -ErrorAction SilentlyContinue
        $alive = @(Get-Descendants $rootPid | Where-Object { Get-Process -Id $_ -ErrorAction SilentlyContinue })
        if (-not $rootAlive -and $alive.Count -eq 0) {
            Write-Warning 'game exited before dumping'
            break
        }
    }
}
}
finally {
    # Always kill the exact tree we launched, even on a terminating error or timeout, then
    # restore the environment this script borrowed from its caller.
    if ($rootPid -gt 0) {
        try { $killed = @(Stop-Tree $rootPid) } catch { $killed = @() }
    }
    Restore-TestEnv
}
Write-Host ("killed: " + ($killed -join ', '))

$log = Join-Path $TmlDir 'tModLoader-Logs\client.log'
if (Test-Path $log) { Copy-Item $log (Join-Path $DumpRoot 'client.log') -Force }

if (-not $ok) {
    if ($sawFirst) {
        Write-Error ("only the first pass set landed within $TimeoutSec s; " +
                     "$last was never written after $startedAt - the sequence is truncated") -ErrorAction Continue
    } else {
        Write-Error "no fresh dump after $TimeoutSec s (expected $probe and $last)" -ErrorAction Continue
    }
    exit 1
}
if (-not (Test-Path $last)) { Write-Error "seq11_out.png disappeared before it could be verified" -ErrorAction Continue; exit 1 }
$lastItem = Get-Item $last
if ($lastItem.Length -le 0) { Write-Error "seq11_out.png is empty" -ErrorAction Continue; exit 1 }
Write-Host ("dump ready: seq11_out.png " + $lastItem.LastWriteTime.ToString('HH:mm:ss'))
exit 0
