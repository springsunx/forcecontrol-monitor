param(
    [string]$OutputDir,
    [string]$SQLiteDll,
    [switch]$RunTests
)

$ErrorActionPreference = 'Stop'
$source = Split-Path -Parent $MyInvocation.MyCommand.Path
$repo = Split-Path -Parent $source
if (!$OutputDir) { $OutputDir = Join-Path $source 'bin' }
if (!(Test-Path -LiteralPath $OutputDir)) { New-Item -ItemType Directory -Path $OutputDir | Out-Null }
$OutputDir = (Resolve-Path -LiteralPath $OutputDir).Path
$compiler = Join-Path $env:windir 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
$files = @('Program.cs','RtuReader.cs','DurableStore.cs','HistoricalReports.cs','DashboardSite.cs','DashboardConfiguration.cs','CollectorWindowsService.cs',
    'installer\CemsTray.cs','installer\CollectorSettingsForm.cs','installer\CollectorServiceControl.cs') |
    ForEach-Object { Join-Path $source $_ }
$assets = @('index.html','masthead.css','styles.css','dashboard.js','history.html','history.css','history.js','viewer-presence.js') | ForEach-Object {
    '/resource:' + (Join-Path $repo ('dashboard\public\' + $_)) + ',CemsDashboard.' + $_
}
$options = @('/nologo','/optimize+','/target:exe','/platform:x86','/codepage:65001','/define:WIN7','/r:System.Web.Extensions.dll',
    '/r:System.ServiceProcess.dll','/r:System.Windows.Forms.dll','/r:System.Drawing.dll')
& $compiler @options @assets "/out:$OutputDir\SerialCollector.exe" @files
if ($LASTEXITCODE) { throw 'Collector compilation failed.' }
if ($SQLiteDll) {
    $destination = Join-Path $OutputDir 'sqlite3.dll'
    $sqlitePath = (Resolve-Path -LiteralPath $SQLiteDll).Path
    if ($sqlitePath -ine $destination) { Copy-Item -LiteralPath $sqlitePath -Destination $destination -Force }
}
if ($RunTests) {
    & $compiler @options @assets /main:DirectTests "/out:$OutputDir\DirectTests.exe" @files (Join-Path $source 'Tests.cs')
    if ($LASTEXITCODE) { throw 'Test compilation failed.' }
    & (Join-Path $OutputDir 'DirectTests.exe')
    if ($LASTEXITCODE) { throw 'Collector tests failed.' }
}
