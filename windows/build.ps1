param([string]$OutputDirectory, [switch]$RunTests)

$ErrorActionPreference = 'Stop'
$source = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $source 'bin' }
$compiler = Join-Path $env:windir 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) { throw 'The Windows .NET Framework x86 compiler is unavailable.' }
$destination = New-Item -ItemType Directory -Path $OutputDirectory -Force
$executable = Join-Path $destination.FullName 'ForceControlAgent.exe'
$manifest = Join-Path $source 'ForceControlAgent.manifest'
$compileOptions = @('/nologo','/target:exe','/platform:x86','/optimize+',
    '/r:Microsoft.CSharp.dll','/r:System.Core.dll','/r:System.Drawing.dll','/r:System.Windows.Forms.dll','/r:System.Web.Extensions.dll')
$sources = @((Join-Path $source 'ForceControlAgent.cs'), (Join-Path $source 'ForceControlReader.cs'))

& $compiler @compileOptions "/win32manifest:$manifest" "/out:$executable" @sources
if ($LASTEXITCODE -ne 0) { throw 'The agent build failed.' }
Write-Output $executable

if ($RunTests) {
    $test = Join-Path $destination.FullName 'HistoryAlignmentTests.exe'
    $testSource = Join-Path (Split-Path -Parent $source) 'tests\HistoryAlignmentTests.cs'
    & $compiler @compileOptions /main:HistoryAlignmentTests "/out:$test" @sources $testSource
    if ($LASTEXITCODE -ne 0) { throw 'The history alignment test build failed.' }
    & $test
    if ($LASTEXITCODE -ne 0) { throw 'The history alignment test failed.' }
}
