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

    $probeDirectory = Join-Path $destination.FullName ('launcher-test-' + [Guid]::NewGuid().ToString('N'))
    $launcher = Join-Path $probeDirectory 'Start-ForceControlAgent.ps1'
    $probe = Join-Path $probeDirectory 'ForceControlAgent.exe'
    $probeSource = Join-Path (Split-Path -Parent $source) 'tests\LauncherWarningProbe.cs'
    try {
        New-Item -ItemType Directory -Path $probeDirectory | Out-Null
        Copy-Item -LiteralPath (Join-Path $source 'Start-ForceControlAgent.ps1') -Destination $launcher
        Set-Content -LiteralPath (Join-Path $probeDirectory 'agent.json') -Value '{}' -Encoding ASCII
        & $compiler @compileOptions "/out:$probe" $probeSource
        if ($LASTEXITCODE -ne 0) { throw 'The launcher test build failed.' }
        $probeArgs = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', ('"{0}"' -f $launcher))
        $probeRun = Start-Process -FilePath 'powershell.exe' -ArgumentList $probeArgs -WindowStyle Hidden -Wait -PassThru
        if ($probeRun.ExitCode -ne 23) { throw 'The launcher did not preserve the agent exit code after a warning.' }
        $stdout = [IO.File]::ReadAllText((Join-Path $probeDirectory 'agent.stdout.log')).Trim()
        $stderr = [IO.File]::ReadAllText((Join-Path $probeDirectory 'agent.stderr.log')).Trim()
        if ($stdout -ne 'process continued after warning' -or $stderr -ne 'simulated live collector timeout') {
            throw 'The launcher did not separate agent output and warnings.'
        }
        Write-Output 'Launcher warning regression test passed.'
    } finally {
        foreach ($name in @('Start-ForceControlAgent.ps1','ForceControlAgent.exe','agent.json','agent.stdout.log','agent.stderr.log')) {
            $file = Join-Path $probeDirectory $name
            if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file }
        }
        if (Test-Path -LiteralPath $probeDirectory) { Remove-Item -LiteralPath $probeDirectory }
    }
}
