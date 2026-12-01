$ErrorActionPreference = 'Stop'
$directory = Split-Path -Parent $MyInvocation.MyCommand.Path
$stderr = Join-Path $directory 'agent.stderr.log'

try {
    $start = New-Object System.Diagnostics.ProcessStartInfo
    $start.FileName = Join-Path ([Environment]::SystemDirectory) 'cmd.exe'
    $start.Arguments = '/d /c .\ForceControlAgent.exe agent.json 1>agent.stdout.log 2>agent.stderr.log'
    $start.WorkingDirectory = $directory
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $process = [Diagnostics.Process]::Start($start)
    try {
        $process.WaitForExit()
        $exitCode = $process.ExitCode
    } finally {
        $process.Dispose()
    }
    exit $exitCode
} catch {
    $line = [DateTime]::UtcNow.ToString('o') + ' Launcher: ' + $_.Exception.Message + [Environment]::NewLine
    [IO.File]::AppendAllText($stderr, $line)
    exit 1
}
