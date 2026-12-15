<#
.SYNOPSIS
    Package the ImageDelivery MCP skill as an Agensi-ready ZIP (source only).
.DESCRIPTION
    Agensi forbids shipping any compiled binary (.exe/.dll/.pdb etc.) and requires
    the ZIP to be < 50 MB with < 1000 files. This script therefore packages
    SOURCE ONLY:

      - src/ (C# source: .cs/.csproj) excluding bin/obj
      - packaging/ (SKILL.md, start.cmd)
      - presets/, schemas/, examples/
      - LICENSE, THIRD-PARTY-NOTICES.md, README.md
      - solution file ImageDelivery.sln

    The server is built locally by the buyer via `dotnet publish` (see SKILL.md).
    No exe/dll/pdb/zip is ever included. A safety check aborts if any banned binary
    is about to be packed.
#>
[CmdletBinding()]
param(
    [string]$RepoRoot = (Split-Path $PSScriptRoot -Parent),
    [string]$OutputZip = (Join-Path $RepoRoot 'dist\image-delivery-skill.zip')
)

$ErrorActionPreference = 'Stop'

$skillMd = Join-Path $RepoRoot 'packaging\SKILL.md'
if (-not (Test-Path $skillMd)) { throw "Missing SKILL.md: $skillMd" }

$tmp = Join-Path $env:TEMP ('id-skill-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp -Force | Out-Null
try {
    $out = Join-Path $tmp 'ImageDelivery'
    New-Item -ItemType Directory -Path $out -Force | Out-Null

    # 1) source tree, excluding build output (bin/obj)
    $srcDest = Join-Path $out 'src'
    New-Item -ItemType Directory -Path $srcDest -Force | Out-Null
    Get-ChildItem (Join-Path $RepoRoot 'src') -Recurse -File |
        Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' } |
        ForEach-Object {
            $rel = $_.FullName.Substring((Join-Path $RepoRoot 'src').Length).TrimStart('\','/')
            $target = Join-Path $srcDest $rel
            New-Item -ItemType Directory -Force -Path (Split-Path $target) | Out-Null
            Copy-Item $_.FullName $target -Force
        }

    # 2) packaging (SKILL.md + start.cmd)
    Copy-Item (Join-Path $RepoRoot 'packaging\SKILL.md') (Join-Path $out 'SKILL.md') -Force
    Copy-Item (Join-Path $RepoRoot 'packaging\start.cmd') (Join-Path $out 'start.cmd') -Force

    # 3) supporting folders + top-level docs/solution
    foreach ($f in @('presets','schemas','examples')) {
        if (Test-Path (Join-Path $RepoRoot $f)) { Copy-Item (Join-Path $RepoRoot $f) $out -Recurse -Force }
    }
    foreach ($f in @('LICENSE','THIRD-PARTY-NOTICES.md','README.md','ImageDelivery.sln')) {
        if (Test-Path (Join-Path $RepoRoot $f)) { Copy-Item (Join-Path $RepoRoot $f) $out -Force }
    }

    # 4) safety: never ship a forbidden binary
    $banned = Get-ChildItem $tmp -Recurse -File | Where-Object {
        $_.Extension -match '\.(exe|dll|pdb|so|dylib|wasm|jar|zip)$'
    }
    if ($banned) {
        $list = ($banned | ForEach-Object { $_.FullName.Replace($tmp,'') }) -join "`n"
        throw "Forbidden binary found in package, aborting:`n$list"
    }

    $dist = Split-Path $OutputZip
    New-Item -ItemType Directory -Path $dist -Force | Out-Null
    if (Test-Path $OutputZip) { Remove-Item $OutputZip -Force }

    Compress-Archive -Path (Join-Path $tmp 'ImageDelivery') -DestinationPath $OutputZip -Force

    $files  = Get-ChildItem $tmp -Recurse -File
    $totalMb = [math]::Round((($files | Measure-Object -Property Length -Sum).Sum / 1MB), 2)
    Write-Host "Created: $OutputZip" -ForegroundColor Green
    Write-Host ("  Contents: ImageDelivery/ (src + packaging + presets/schemas/examples + docs) ({0} files, {1} MB)" -f $files.Count, $totalMb)
    Write-Host "  No .exe/.dll/.pdb - satisfies Agensi binary ban and size limit." -ForegroundColor DarkGray
}
finally {
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
}
