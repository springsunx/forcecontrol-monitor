param(
    [Parameter(Mandatory=$true)][string]$SQLiteDll,
    [Parameter(Mandatory=$true)][string]$OutputDir,
    [string]$StagingDir,
    [switch]$RunTests
)

$ErrorActionPreference = 'Stop'
$source = Split-Path -Parent $MyInvocation.MyCommand.Path
$direct = Split-Path -Parent $source
if (!(Test-Path -LiteralPath $OutputDir)) { New-Item -ItemType Directory -Path $OutputDir | Out-Null }
$OutputDir = (Resolve-Path -LiteralPath $OutputDir).Path
$SQLiteDll = (Resolve-Path -LiteralPath $SQLiteDll).Path
if (!$StagingDir) { $StagingDir = Join-Path $direct 'bin\integrated-payload' }
& (Join-Path $direct 'build-win7.ps1') -OutputDir $StagingDir -SQLiteDll $SQLiteDll -RunTests:$RunTests
$staging = (Resolve-Path -LiteralPath $StagingDir).Path
foreach ($name in @('BOCON-RTU.json','README.md','Install-Tray.ps1')) {
    Copy-Item -LiteralPath (Join-Path $source $name) -Destination $staging -Force
}
$launcher = [IO.File]::ReadAllText((Join-Path $source 'Install-CEMS.cmd')) -replace '\r?\n', "`r`n"
[IO.File]::WriteAllText((Join-Path $staging 'Install-CEMS.cmd'),$launcher,[Text.Encoding]::ASCII)
$setupScript = [IO.File]::ReadAllText((Join-Path $source 'Install-CEMS.ps1'))
[IO.File]::WriteAllText((Join-Path $staging 'Install-CEMS.ps1'),$setupScript,(New-Object Text.UTF8Encoding($true)))
$compiler = Join-Path $env:windir 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
$files = @('Install-CEMS.cmd','Install-CEMS.ps1','SerialCollector.exe','sqlite3.dll','Install-Tray.ps1','BOCON-RTU.json','README.md') |
    ForEach-Object { Join-Path $staging $_ }
$archive = Join-Path $OutputDir 'Win7-CEMS-Service.zip'
$setup = Join-Path $OutputDir 'Setup-CEMS-Win7-Service.exe'
Compress-Archive -LiteralPath $files -DestinationPath $archive -Force
& $compiler /nologo /optimize+ /target:exe /platform:x86 /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll `
    "/win32manifest:$source\CemsSetupLauncher.manifest" "/resource:$archive,CemsSetup.zip" "/out:$setup" "$source\CemsSetupLauncher.cs"
if ($LASTEXITCODE) { throw 'Single-file installer compilation failed.' }
$hashes = foreach ($path in @($setup,$archive)) {
    '{0}  {1}' -f (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant(),(Split-Path -Leaf $path)
}
[IO.File]::WriteAllLines((Join-Path $OutputDir 'Win7-CEMS-Service-SHA256.txt'),$hashes,[Text.Encoding]::ASCII)
Get-Item -LiteralPath $setup,$archive | Select-Object Name,Length
