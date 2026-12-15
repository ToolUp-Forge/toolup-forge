#Requires -Version 7.0
<#
.SYNOPSIS
    Emits a selection manifest for the selected test lane.

.DESCRIPTION
    Supports both dispatch modes:
      --base <sha> --head <sha> [--declared <file>] [--map <file|none>] [--source <declared|graph>] --out <manifest>
      --paths <file>            [--declared <file>] [--map <file|none>] [--source <declared|graph>] --out <manifest>

    Omits [CmdletBinding()] so --out never collides with PowerShell's
    -OutVariable common parameter.
#>

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$base = $null
$head = $null
$paths = $null
$declared = $null
$map = $null
$source = $null
$out = $null

$i = 0
while ($i -lt $args.Count) {
    $flag = [string]$args[$i]
    switch ($flag) {
        '--base' {
            $i++
            if ($i -ge $args.Count) { throw 'select-tests.ps1: --base requires a value.' }
            $base = [string]$args[$i]
        }
        '--head' {
            $i++
            if ($i -ge $args.Count) { throw 'select-tests.ps1: --head requires a value.' }
            $head = [string]$args[$i]
        }
        '--paths' {
            $i++
            if ($i -ge $args.Count) { throw 'select-tests.ps1: --paths requires a value.' }
            $paths = [string]$args[$i]
        }
        '--declared' {
            $i++
            if ($i -ge $args.Count) { throw 'select-tests.ps1: --declared requires a value.' }
            $declared = [string]$args[$i]
        }
        '--map' {
            $i++
            if ($i -ge $args.Count) { throw 'select-tests.ps1: --map requires a value.' }
            $map = [string]$args[$i]
        }
        '--source' {
            $i++
            if ($i -ge $args.Count) { throw 'select-tests.ps1: --source requires a value.' }
            $source = [string]$args[$i]
        }
        '--out' {
            $i++
            if ($i -ge $args.Count) { throw 'select-tests.ps1: --out requires a value.' }
            $out = [string]$args[$i]
        }
        default {
            throw "select-tests.ps1: unknown argument '$flag'."
        }
    }
    $i++
}

if ([string]::IsNullOrWhiteSpace($out)) {
    throw 'select-tests.ps1: --out <manifest> is required.'
}

$hasRange = (-not [string]::IsNullOrWhiteSpace($base)) -or (-not [string]::IsNullOrWhiteSpace($head))
$hasPaths = -not [string]::IsNullOrWhiteSpace($paths)

if (($hasRange -and $hasPaths) -or (-not $hasRange -and -not $hasPaths)) {
    throw 'select-tests.ps1: pass exactly one of (--base <sha> --head <sha>) or (--paths <file>).'
}

if ($hasRange -and ([string]::IsNullOrWhiteSpace($base) -or [string]::IsNullOrWhiteSpace($head))) {
    throw 'select-tests.ps1: both --base and --head are required when using a commit range.'
}

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$buildProject = Join-Path $repoRoot 'Build.fsproj'
$callerCwd = (Get-Location).Path

function Resolve-CallerPath([string] $path) {
    if ([System.IO.Path]::IsPathRooted($path)) {
        [System.IO.Path]::GetFullPath($path)
    }
    else {
        [System.IO.Path]::GetFullPath([System.IO.Path]::Combine($callerCwd, $path))
    }
}

$outFull = Resolve-CallerPath $out
$pathsFull = if ($paths) { Resolve-CallerPath $paths } else { $null }
$declaredFull = if ($declared) { Resolve-CallerPath $declared } else { $null }
$mapArg = if ($map -and $map -ne 'none') {
    if (Test-Path -LiteralPath (Join-Path $repoRoot $map)) { $map } else { Resolve-CallerPath $map }
} else { $map }

$selectArgs = [System.Collections.Generic.List[string]]::new()
$selectArgs.Add('Select')
if ($hasRange) {
    $selectArgs.Add('--base'); $selectArgs.Add($base)
    $selectArgs.Add('--head'); $selectArgs.Add($head)
}
else {
    $selectArgs.Add('--paths'); $selectArgs.Add($pathsFull)
}
if ($declaredFull) {
    $selectArgs.Add('--declared'); $selectArgs.Add($declaredFull)
}
if ($mapArg) {
    $selectArgs.Add('--map'); $selectArgs.Add($mapArg)
}
if ($source) {
    $selectArgs.Add('--source'); $selectArgs.Add($source)
}
$selectArgs.Add('--out'); $selectArgs.Add($outFull)

$prevNodeReuse = $env:MSBUILDDISABLENODEREUSE
$prevServer = $env:DOTNET_CLI_USE_MSBUILD_SERVER
$env:MSBUILDDISABLENODEREUSE = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'

function Test-BuildDllFresh([string] $root, [string] $dllPath) {
    if (-not (Test-Path -LiteralPath $dllPath)) { return $false }
    $dllTime = [System.IO.File]::GetLastWriteTimeUtc($dllPath)
    foreach ($f in [System.IO.Directory]::EnumerateFiles($root, '*.*', [System.IO.SearchOption]::TopDirectoryOnly)) {
        if ($f -match '\.(fs|fsproj|props|targets)$' -and [System.IO.File]::GetLastWriteTimeUtc($f) -gt $dllTime) {
            return $false
        }
    }
    foreach ($dir in @('src', 'proofs')) {
        $sub = [System.IO.Path]::Combine($root, $dir)
        if ([System.IO.Directory]::Exists($sub)) {
            foreach ($f in [System.IO.Directory]::EnumerateFiles($sub, '*.*', [System.IO.SearchOption]::AllDirectories)) {
                if ($f -match '[\\/](bin|obj)[\\/]') { continue }
                if ($f -match '\.(fs|fsproj|props|targets)$' -and [System.IO.File]::GetLastWriteTimeUtc($f) -gt $dllTime) {
                    return $false
                }
            }
        }
    }
    return $true
}

Push-Location $repoRoot
try {
    $buildDll = [System.IO.Path]::Combine($repoRoot, 'bin', 'Debug', 'net10.0', 'Build.dll')
    if (Test-BuildDllFresh $repoRoot $buildDll) {
        & dotnet exec $buildDll @selectArgs
    }
    else {
        $assetsFile = Join-Path (Join-Path $repoRoot 'obj') 'project.assets.json'
        if (Test-Path -LiteralPath $assetsFile) {
            & dotnet run --project $buildProject --no-restore -- @selectArgs
        }
        else {
            & dotnet run --project $buildProject -- @selectArgs
        }
    }

    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
}
finally {
    Pop-Location
    $env:MSBUILDDISABLENODEREUSE = $prevNodeReuse
    $env:DOTNET_CLI_USE_MSBUILD_SERVER = $prevServer
}
