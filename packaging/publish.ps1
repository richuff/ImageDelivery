param()
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
Set-Location -LiteralPath $projectRoot
$env:DOTNET_CLI_HOME = Join-Path $projectRoot '.local\dotnet'
$env:NUGET_PACKAGES = Join-Path $projectRoot '.local\packages'
$env:TEMP = Join-Path $projectRoot '.local\temp'
$env:TMP = $env:TEMP
$env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $projectRoot '.local\bundle-cache'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
New-Item -ItemType Directory -Path $env:TEMP -Force | Out-Null
dotnet build ImageDelivery.sln -c Release --nologo
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
dotnet run --project tests/ImageDelivery.Tests/ImageDelivery.Tests.csproj -c Release --no-build -- $projectRoot
if ($LASTEXITCODE -ne 0) { throw 'Integration tests failed.' }
$stage = Join-Path $projectRoot ('dist\staging-' + [guid]::NewGuid().ToString('N') + '\ImageDelivery')
dotnet publish src/ImageDelivery/ImageDelivery.csproj -c Release -r win-x64 --self-contained true -p:IncludeNativeLibrariesForSelfExtract=false -p:IncludeAllContentForSelfExtract=false -o $stage --nologo
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
Copy-Item -LiteralPath (Join-Path $projectRoot 'packaging\SKILL.md') -Destination $stage
Copy-Item -LiteralPath (Join-Path $projectRoot 'packaging\start.cmd') -Destination $stage
# .NET's single-file host statically includes its runtime; SkiaSharp is the adjacent native DLL.
foreach ($native in @('libSkiaSharp.dll')) {
    if (-not (Test-Path -LiteralPath (Join-Path $stage $native))) { throw "Required adjacent native library missing: $native" }
}
foreach ($file in @('README.md', 'LICENSE', 'THIRD-PARTY-NOTICES.md')) { Copy-Item -LiteralPath (Join-Path $projectRoot $file) -Destination $stage }
foreach ($folder in @('presets', 'schemas', 'examples')) { Copy-Item -LiteralPath (Join-Path $projectRoot $folder) -Destination $stage -Recurse }
$licenses = Join-Path $stage 'licenses'
New-Item -ItemType Directory -Path $licenses -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $env:NUGET_PACKAGES 'skiasharp\3.119.1\LICENSE.txt') -Destination (Join-Path $licenses 'SkiaSharp-LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $env:NUGET_PACKAGES 'skiasharp.nativeassets.win32\3.119.1\LICENSE.txt') -Destination (Join-Path $licenses 'SkiaSharp-native-LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $env:NUGET_PACKAGES 'skiasharp.nativeassets.win32\3.119.1\THIRD-PARTY-NOTICES.txt') -Destination (Join-Path $licenses 'SkiaSharp-THIRD-PARTY-NOTICES.txt')
$runtimePackage = Join-Path $env:NUGET_PACKAGES 'microsoft.netcore.app.runtime.win-x64'
$runtime = Get-ChildItem -LiteralPath $runtimePackage -Directory | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
foreach ($file in @('LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT')) { Copy-Item -LiteralPath (Join-Path $runtime.FullName $file) -Destination (Join-Path $licenses ('dotnet-' + $file)) }
$zip = Join-Path $projectRoot 'dist\ImageDelivery-win-x64.zip'
$publishedExe = Join-Path $stage 'ImageDelivery.exe'
$releaseInfo = [ordered]@{
    version = '0.1.2'
    exe_sha256 = (Get-FileHash -LiteralPath $publishedExe -Algorithm SHA256).Hash.ToLowerInvariant()
    id_format = 'Guid.ToString("N"): 32 lowercase hexadecimal characters'
}
$releaseInfo | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $stage 'release.json') -Encoding utf8
Compress-Archive -LiteralPath $stage -DestinationPath $zip -Force
$unpacked = Join-Path $projectRoot ('dist\verified-' + [guid]::NewGuid().ToString('N'))
Expand-Archive -LiteralPath $zip -DestinationPath $unpacked
$exe = Join-Path $unpacked 'ImageDelivery\ImageDelivery.exe'
& (Join-Path $projectRoot 'tests\Test-PublishedStartup.ps1') -PackageDirectory (Split-Path -Parent $exe)
# Keep extraction deliberately impossible for the full image-processing integration suite too.
$blockedExtract = Join-Path $projectRoot '.local\extraction-blocker.txt'
[IO.File]::WriteAllText($blockedExtract, 'This is a regular file, not a directory.')
$env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $blockedExtract 'extract'
dotnet run --project tests/ImageDelivery.Tests/ImageDelivery.Tests.csproj -c Release --no-build -- $projectRoot $exe
if ($LASTEXITCODE -ne 0) { throw 'Packaged EXE integration tests failed.' }
Get-FileHash -LiteralPath $zip -Algorithm SHA256 | Format-List
(Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant() | Set-Content -LiteralPath ($zip + '.sha256') -Encoding ascii
Write-Output ('Release ZIP: ' + $zip)
