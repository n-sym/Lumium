# Sequential A/B of the RC march switches in ONE deterministic scene.
#
# The autotest harness drives the camera to the same place and forces the clock to noon, so
# two runs of it land on the same picture - which is the only way a GPU timestamp from one
# run may be compared with another (the same-session comparison is the panel, for a human).
#
#   run 1 (a_default): shipped defaults (RC_SKYTAPS/RC_MARCHCAP unset)
#   run 2 (b_cap50):   RC_SKYTAPS=1, RC_MARCHCAP=0.50
#   run 3 (c_cap35):   RC_SKYTAPS=1, RC_MARCHCAP=0.35
#
# Each run's client.log is copied aside before the next launch overwrites it.

param(
    [string]$TmlLog = 'D:\Steam\steamapps\common\tModLoader\tModLoader-Logs\client.log',
    [string]$OutDir = "$PSScriptRoot\..\ab_runs"
)

$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$marchVars = @('RC_SOLID_ANALYTIC', 'RC_SKYTAPS', 'RC_MARCHCAP')

function ClearMarchEnv {
    foreach ($k in $marchVars) {
        Remove-Item "Env:$k" -ErrorAction SilentlyContinue
    }
}

function RunOne([string]$tag, [hashtable]$env) {
    ClearMarchEnv
    foreach ($k in $env.Keys) { Set-Item "Env:$k" $env[$k] }
    Write-Host "=== $tag ==="
    & "$PSScriptRoot\autotest.ps1" | ForEach-Object { if ($_ -match 'dump ready') { Write-Host $_ } }
    if (Test-Path $TmlLog) {
        Copy-Item $TmlLog (Join-Path $OutDir "$tag.log") -Force
        Write-Host "saved -> ab_runs/$tag.log"
    }
}

try {
    RunOne 'a_default'    @{}
    RunOne 'b_cap50'      @{ RC_SKYTAPS = '1'; RC_MARCHCAP = '0.50' }
    RunOne 'c_cap35'      @{ RC_SKYTAPS = '1'; RC_MARCHCAP = '0.35' }
}
finally {
    ClearMarchEnv
}
Write-Host "done"
