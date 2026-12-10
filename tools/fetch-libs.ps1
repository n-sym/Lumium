#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Restores the managed Direct3D 11 bindings (Vortice / SharpGen) into ./lib from NuGet.

.DESCRIPTION
    The mod references those assemblies by file: build.txt lists them in dllReferences and
    the csproj has a <Reference> to lib\<name>.dll for each. lib/ is therefore a build
    input, not source - it is NOT tracked in git. Run this once after cloning:

        pwsh -File tools/fetch-libs.ps1

    Every file is pinned by package version AND SHA-256, so a restored lib/ is
    byte-identical to the one the shipped .tmod was built against. That matters here: a
    silent NuGet republish, a different TFM pick (net9/net10), or a newer SharpGen beta
    would change the interop ABI under code that is generated against the exact layout -
    the build would still succeed and the mod would fail at runtime instead.

    To move to a new Vortice/SharpGen version: change the version, restore once with
    -Force, then copy the new SHA-256 values from the "got <hash>" error message into the
    manifest below (or run -UpdateHashes to rewrite them in place).

.EXAMPLE
    pwsh -File tools/fetch-libs.ps1

.EXAMPLE
    # NuGet mirror (mainland China) and ignore the download cache
    pwsh -File tools/fetch-libs.ps1 -Source https://nuget.cdn.azure.cn/v3-flatcontainer -Force
#>
[CmdletBinding()]
param(
    # Flat-container base URL of the NuGet feed. Any v3 mirror that serves
    # /{id}/{version}/{id}.{version}.nupkg works.
    [string] $Source = 'https://api.nuget.org/v3-flatcontainer',

    # Where the DLLs end up. Defaults to <repo>/lib.
    [string] $Destination = (Join-Path (Split-Path -Parent $PSScriptRoot) 'lib'),

    # Downloaded .nupkg cache. Defaults to %TEMP%\rc-nuget.
    [string] $CacheDir = (Join-Path ([System.IO.Path]::GetTempPath()) 'rc-nuget'),

    # Re-download even when the cache already holds the package.
    [switch] $Force,

    # Rewrite the SHA-256 values in this file from what was actually downloaded. Use this
    # only when intentionally bumping a package version.
    [switch] $UpdateHashes
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# ---------------------------------------------------------------------------------------
# Manifest: package id / version / path inside the .nupkg / expected SHA-256.
# Keep this list in sync with build.txt dllReferences.
# ---------------------------------------------------------------------------------------
$manifest = @(
    [pscustomobject]@{
        Package = 'Vortice.Direct3D11'; Version = '3.8.3'
        Entry   = 'lib/net8.0/Vortice.Direct3D11.dll'
        Sha256  = 'BB5DB514F1C4D32B23564EF48231189F17C98854B078EC4C9FFE78DA05445AB4'
    }
    [pscustomobject]@{
        Package = 'Vortice.DirectX'; Version = '3.8.3'
        Entry   = 'lib/net8.0/Vortice.DirectX.dll'
        Sha256  = 'F2592742CB433466EA685A669E55720B0D604A4EF1FB6E13625242A102E64EC6'
    }
    [pscustomobject]@{
        Package = 'Vortice.DXGI'; Version = '3.8.3'
        Entry   = 'lib/net8.0/Vortice.DXGI.dll'
        Sha256  = 'DBE7E6B76641843DD5B7B2C250335199538C2EB6DF530F96B654E871824949C0'
    }
    [pscustomobject]@{
        Package = 'Vortice.Mathematics'; Version = '2.1.0'
        Entry   = 'lib/net8.0/Vortice.Mathematics.dll'
        Sha256  = '525A67F1F998B557D35554406CE5744A26C8D1ABD5321B383A07FAD8E86AB8DC'
    }
    [pscustomobject]@{
        Package = 'SharpGen.Runtime'; Version = '2.4.2-beta'
        Entry   = 'lib/net8.0/SharpGen.Runtime.dll'
        Sha256  = '409AA1B082136C5FBA1FCF363EF91739551691979F237C9BC0E93CF6778427B7'
    }
    [pscustomobject]@{
        Package = 'SharpGen.Runtime.COM'; Version = '2.4.2-beta'
        Entry   = 'lib/net8.0/SharpGen.Runtime.COM.dll'
        Sha256  = '28DEB56E87EE908DCE10094B666C5B603E3F01EF5B1C92603B0E7ED49B9B60AE'
    }
)

function Get-Sha256Hex([byte[]] $bytes) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return ([System.BitConverter]::ToString($sha.ComputeHash($bytes)) -replace '-', '') }
    finally { $sha.Dispose() }
}

function Get-NupkgPath([string] $package, [string] $version) {
    $id = $package.ToLowerInvariant()
    $ver = $version.ToLowerInvariant()
    Join-Path $CacheDir "$id.$ver.nupkg"
}

function Save-Nupkg([string] $package, [string] $version) {
    $path = Get-NupkgPath $package $version
    if ((Test-Path $path) -and -not $Force) { return $path }

    $url = '{0}/{1}/{2}/{1}.{2}.nupkg' -f $Source.TrimEnd('/'), $package.ToLowerInvariant(), $version.ToLowerInvariant()
    Write-Host ("  downloading {0} {1}" -f $package, $version) -ForegroundColor DarkGray
    try {
        Invoke-WebRequest -Uri $url -OutFile $path -UseBasicParsing
    }
    catch {
        throw "Failed to download $url`n  $($_.Exception.Message)`n  If nuget.org is unreachable, pass -Source <mirror flat-container URL>."
    }
    return $path
}

function Read-NupkgEntry([string] $nupkg, [string] $entryName) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem -ErrorAction SilentlyContinue
    $zip = [System.IO.Compression.ZipFile]::OpenRead($nupkg)
    try {
        $want = $entryName.Replace('\', '/')
        $entry = $zip.Entries | Where-Object { $_.FullName.Replace('\', '/') -ieq $want } | Select-Object -First 1
        if (-not $entry) {
            $available = ($zip.Entries | Where-Object { $_.FullName -match '/lib/' } | ForEach-Object { $_.FullName }) -join ', '
            throw "Entry '$entryName' not found in $(Split-Path -Leaf $nupkg). Available: $available"
        }
        $input = $entry.Open()
        try {
            $buffer = New-Object System.IO.MemoryStream
            $input.CopyTo($buffer)
            return , $buffer.ToArray()
        }
        finally { $input.Dispose() }
    }
    finally { $zip.Dispose() }
}

# ---------------------------------------------------------------------------------------
# main
# ---------------------------------------------------------------------------------------
try {
    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    New-Item -ItemType Directory -Force -Path $CacheDir | Out-Null

    Write-Host "lib <- $Source" -ForegroundColor Cyan
    $added = 0; $replaced = 0; $unchanged = 0; $mismatched = 0
    $result = @()

    for ($i = 0; $i -lt $manifest.Count; $i++) {
        $item = $manifest[$i]
        $tag = '[{0}/{1}]' -f ($i + 1), $manifest.Count
        $name = Split-Path -Leaf $item.Entry
        $target = Join-Path $Destination $name

        $nupkg = Save-Nupkg $item.Package $item.Version
        [byte[]] $bytes = Read-NupkgEntry $nupkg $item.Entry
        $hash = Get-Sha256Hex $bytes

        if ($hash -ne $item.Sha256) {
            $mismatched++
            if ($UpdateHashes) {
                Write-Host ("{0} {1} {2}: hash changed, rewriting manifest" -f $tag, $item.Package, $item.Version) -ForegroundColor Yellow
                $result += [pscustomobject]@{ Package = $item.Package; Version = $item.Version; Entry = $item.Entry; Sha256 = $hash }
                continue
            }
            throw ("SHA-256 mismatch for {0} {1} -> {2}`n  expected {3}`n  got      {4}`n  The package on the feed is not the one this repo was built against. If the bump is intentional, re-run with -UpdateHashes." -f `
                    $item.Package, $item.Version, $item.Entry, $item.Sha256, $hash)
        }
        $result += [pscustomobject]@{ Package = $item.Package; Version = $item.Version; Entry = $item.Entry; Sha256 = $hash }

        $state = 'new'
        if (Test-Path $target) {
            $oldHash = Get-Sha256Hex ([System.IO.File]::ReadAllBytes($target))
            if ($oldHash -eq $hash) { $state = 'unchanged' }
            else { $state = 'replaced' }
        }

        switch ($state) {
            'new' { $added++ }
            'replaced' { $replaced++ }
            'unchanged' { $unchanged++ }
        }
        if ($state -ne 'unchanged') {
            [System.IO.File]::WriteAllBytes($target, $bytes)
        }

        $color = switch ($state) { 'new' { 'Green' } 'replaced' { 'Yellow' } default { 'DarkGray' } }
        Write-Host ("{0} {1,-22} {2,-10} -> {3,-28} {4}" -f $tag, $item.Package, $item.Version, $name, $state) -ForegroundColor $color
    }

    if ($UpdateHashes) {
        # Rewrite the Sha256 = '...' literals in manifest order (six of them, one per entry).
        $queue = [System.Collections.Generic.Queue[string]]::new()
        foreach ($r in $result) { $queue.Enqueue($r.Sha256) }
        $text = [System.IO.File]::ReadAllText($PSCommandPath)
        $text = [regex]::Replace($text, "(?<=Sha256\s*=\s*')[0-9A-Fa-f]{64}(?=')", { param($m) $queue.Dequeue() })
        [System.IO.File]::WriteAllText($PSCommandPath, $text)
        Write-Host "manifest updated - review the diff before committing" -ForegroundColor Yellow
    }

    Write-Host ""
    Write-Host ("lib/ ready: {0} added, {1} replaced, {2} unchanged ({3} packages)" -f `
            $added, $replaced, $unchanged, ($manifest.Package | Sort-Object -Unique).Count) -ForegroundColor Cyan
    if ($mismatched -gt 0) { Write-Host ("{0} hash mismatch(es) accepted via -UpdateHashes" -f $mismatched) -ForegroundColor Yellow }
    exit 0
}
catch {
    Write-Host "FAILED: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
