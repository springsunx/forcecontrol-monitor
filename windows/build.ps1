param([string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
$source = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $source 'bin' }
$compiler = Join-Path $env:windir 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) { throw 'The Windows .NET Framework x86 compiler is unavailable.' }
$destination = New-Item -ItemType Directory -Path $OutputDirectory -Force
$executable = Join-Path $destination.FullName 'ForceControlAgent.exe'
$manifest = Join-Path $source 'ForceControlAgent.manifest'

& $compiler /nologo /target:exe /platform:x86 /optimize+ "/win32manifest:$manifest" "/out:$executable" `
    /r:Microsoft.CSharp.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll `
    (Join-Path $source 'ForceControlAgent.cs') (Join-Path $source 'ForceControlReader.cs')
if ($LASTEXITCODE -ne 0) { throw 'The agent build failed.' }
Write-Output $executable
