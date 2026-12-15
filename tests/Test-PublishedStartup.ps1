param([Parameter(Mandatory=$true)][string]$PackageDirectory)
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$package = [IO.Path]::GetFullPath($PackageDirectory)
$evidence = Join-Path $projectRoot ('tests\artifacts\startup-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $evidence | Out-Null
$blocker = Join-Path $evidence 'not-a-directory'
[IO.File]::WriteAllText($blocker, 'Extraction must not be needed: this is a file, not a directory.')
$oldExtract = $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR
try {
    # A path beneath a regular file is impossible to create, even with administrator privileges.
    $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $blocker 'extract'
    foreach ($entry in @('ImageDelivery.exe', 'start.cmd')) {
        $stdout = Join-Path $evidence ($entry + '.stdout.jsonl')
        $stderr = Join-Path $evidence ($entry + '.stderr.txt')
        $target = Join-Path $package $entry
        $smoke = Join-Path $PSScriptRoot 'mcp-smoke.cmd'
        $state = Join-Path $evidence 'state'
        $command = '""' + $smoke + '" "' + $target + '" "' + $state + '""'
        $process = Start-Process -FilePath $env:ComSpec -ArgumentList @('/d', '/s', '/c', $command) -WindowStyle Hidden -Wait -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr
        if ($process.ExitCode -ne 0) { throw "$entry exited $($process.ExitCode): $(Get-Content -LiteralPath $stderr -Raw)" }
        if ((Get-Item -LiteralPath $stderr).Length -ne 0) { throw "$entry wrote stderr." }
        $lines = @(Get-Content -LiteralPath $stdout)
        if ($lines.Count -ne 2) { throw "$entry returned $($lines.Count) lines, expected 2." }
        $init = $lines[0] | ConvertFrom-Json
        $list = $lines[1] | ConvertFrom-Json
        if ($init.id -ne 1 -or $init.result.protocolVersion -ne '2025-06-18') { throw 'Invalid initialize response.' }
        $names = @($list.result.tools | ForEach-Object { $_.name })
        if ($list.id -ne 2 -or ($names -join ',') -ne 'list_images,process_images,verify_output,undo_last') { throw 'Unexpected tools/list response.' }
        Write-Output "PASS cmd echo pipeline -> ${entry}: exit=0, stderr=empty, initialize=OK, tools=$($names -join ',')"
    }
    if (Test-Path -LiteralPath (Join-Path $package '.extract')) { throw 'Unexpected native extraction directory was created.' }
    if (Test-Path -LiteralPath (Join-Path $evidence 'state')) { throw 'Read-only initialization created state.' }
    Write-Output 'PASS no .extract or state directory created'
    Write-Output "Startup evidence: $evidence"
} finally {
    $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = $oldExtract
}
