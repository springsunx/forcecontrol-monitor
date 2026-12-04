param(
    [string]$BindAddress,
    [string]$SerialPort,
    [int]$Port = 8786,
    [string]$RemoteScope = 'LocalSubnet',
    [string]$InstallDir,
    [Alias('TaskName')][string]$ServiceName = 'CEMS-Integrated',
    [string]$ProfilePath,
    [switch]$CheckOnly,
    [switch]$HoldWindow
)

$ErrorActionPreference = 'Stop'
$scriptPath = $MyInvocation.MyCommand.Path
$package = Split-Path -Parent $scriptPath
$netsh = Join-Path $env:SystemRoot 'System32\netsh.exe'
$portExplicit = $PSBoundParameters.ContainsKey('Port')
$scopeExplicit = $PSBoundParameters.ContainsKey('RemoteScope')
$exitCode = 0

function Invoke-Native([string]$path, [string[]]$arguments, [switch]$Optional) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $result = & $path @arguments 2>&1 | Out-String
        $code = $LASTEXITCODE
    } finally { $ErrorActionPreference = $previous }
    if (!$Optional -and $code -ne 0) { throw "$path ($code) $($result.Trim())" }
    return $result
}

function Read-IPv4([string]$value) {
    $ip = $null
    if ($value -notmatch '^\d{1,3}(\.\d{1,3}){3}$' -or ![Net.IPAddress]::TryParse($value, [ref]$ip) -or
        $ip.Equals([Net.IPAddress]::Any) -or [Net.IPAddress]::IsLoopback($ip) -or $ip.ToString() -ne $value) {
        throw "IPv4 地址无效 $value"
    }
    return $ip.ToString()
}

function Get-LocalScope([string]$scope) {
    foreach ($entry in $scope.Split(',')) {
        $target = $entry.Trim()
        if ($target -ieq 'LocalSubnet') { 'LocalSubnet'; continue }
        if ($target -match '^([^/]+)/([1-9]|[12][0-9]|3[0-2])$') {
            $address = Read-IPv4 $matches[1]
            "$address/$($matches[2])"
        } else { Read-IPv4 $target }
    }
}

function Test-Listener([string]$address, [int]$number) {
    $client = New-Object Net.Sockets.TcpClient
    try {
        $pending = $client.BeginConnect($address, $number, $null, $null)
        if (!$pending.AsyncWaitHandle.WaitOne(500)) { return $false }
        $client.EndConnect($pending)
        return $true
    } catch { return $false }
    finally { $client.Close() }
}

function Set-PrivateDirectory([string]$directory) {
    $acl = New-Object Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($sid in @('S-1-5-18', 'S-1-5-32-544')) {
        $who = New-Object Security.Principal.SecurityIdentifier($sid)
        $rule = New-Object Security.AccessControl.FileSystemAccessRule($who, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
        $acl.AddAccessRule($rule)
    }
    [IO.Directory]::SetAccessControl($directory, $acl)
}

function Get-Digest([string]$file) {
    $sha = [Security.Cryptography.SHA256]::Create()
    $stream = [IO.File]::OpenRead($file)
    try { return [BitConverter]::ToString($sha.ComputeHash($stream)) }
    finally { $stream.Close(); $sha.Clear() }
}

function Install-WindowsService([string]$name,[string]$imagePath) {
    New-Service -Name $name -BinaryPathName $imagePath -DisplayName ('CEMS 采集与看板 (' + $name + ')') -StartupType Automatic | Out-Null
    $sc = Join-Path $env:SystemRoot 'System32\sc.exe'
    [void](Invoke-Native $sc @('failure',$name,'reset=','86400','actions=','restart/30000/restart/60000/restart/120000'))
    [void](Invoke-Native $sc @('failureflag',$name,'1'))
}

function Read-Dashboard([string]$url) {
    $request = [Net.HttpWebRequest]::Create($url)
    $request.Proxy = $null
    $request.Timeout = 2000
    $request.ReadWriteTimeout = 2000
    $response = $request.GetResponse()
    $stream = New-Object IO.StreamReader($response.GetResponseStream())
    try { return $stream.ReadToEnd() }
    finally { $stream.Close(); $response.Close() }
}

function Test-InstrumentReadings($values, $points, $requiredFields) {
    if ($null -eq $values) { return $false }
    if ($requiredFields.Count) {
        foreach ($field in $requiredFields) {
            if ($null -eq $values[$field]) { return $false }
        }
        return $true
    }
    foreach ($field in $points.Keys) {
        if ($field -ne 'dataFlag' -and $null -ne $values[$field]) { return $true }
    }
    return $false
}

function Install-Collector {
    $os = Get-WmiObject Win32_OperatingSystem
    if ($os.Version -notlike '6.1.*' -or $os.ProductType -ne 1 -or $os.ServicePackMajorVersion -lt 1) {
        throw '此安装包需要 Windows 7 SP1。'
    }
    $framework = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full' -ErrorAction SilentlyContinue
    if (!$framework -or $framework.Release -lt 379893) { throw '请先安装 .NET Framework 4.5.2 或更高版本。' }
    if ($Port -lt 1 -or $Port -gt 65535 -or $ServiceName -notmatch '^[A-Za-z0-9_-]{1,64}$') { throw '端口或服务名称无效。' }
    if (!$InstallDir) { $InstallDir = Join-Path $env:ProgramData 'CEMS-Integrated' }
    $InstallDir = [IO.Path]::GetFullPath($InstallDir)
    if ($InstallDir -notmatch '^[A-Za-z]:\\.+' -or ((Test-Path -LiteralPath $InstallDir) -and
        ((Get-Item -LiteralPath $InstallDir -Force).Attributes -band [IO.FileAttributes]::ReparsePoint))) {
        throw '请使用本机普通目录。'
    }
    $program = Join-Path $InstallDir 'SerialCollector.exe'
    $configPath = Join-Path $InstallDir 'serial.json'
    $scopePath = Join-Path $InstallDir 'browser-scope.txt'
    $payload = @('SerialCollector.exe','sqlite3.dll')
    foreach ($name in $payload) {
        if (!(Test-Path -LiteralPath (Join-Path $package $name) -PathType Leaf)) { throw "安装包缺少 $name" }
    }
    Add-Type -AssemblyName System.Web.Extensions
    $json = New-Object System.Web.Script.Serialization.JavaScriptSerializer
    $existing = $null
    if (Test-Path -LiteralPath $configPath -PathType Leaf) {
        $configText = [IO.File]::ReadAllText($configPath)
        $existing = $json.DeserializeObject($configText)
        if (!$existing['DashboardEnabled'] -or $existing['UseHttps'] -or $existing['DatabaseFile'] -ne 'measurements.sqlite3' -or
            !(Test-Path -LiteralPath $scopePath -PathType Leaf)) { throw '安装目录内已有其他采集配置，请选择空目录。' }
        if (($BindAddress -and $BindAddress -ne $existing['BindAddress']) -or
            ($SerialPort -and $SerialPort -ne $existing['SerialPort']) -or ($portExplicit -and $Port -ne $existing['Port'])) {
            throw '已安装实例的采集 IP、端口或串口不同。'
        }
        $BindAddress = $existing['BindAddress']
        $SerialPort = $existing['SerialPort']
        $Port = $existing['Port']
        $installedScope = [IO.File]::ReadAllText($scopePath).Trim()
        if ($scopeExplicit -and $RemoteScope -ne $installedScope) { throw '浏览器来源范围与安装记录不同。' }
        $RemoteScope = $installedScope
    } elseif ((Test-Path -LiteralPath $InstallDir) -and (Get-ChildItem -LiteralPath $InstallDir -Force | Select-Object -First 1)) {
        throw '请选择空安装目录，或使用此安装器创建的目录。'
    }
    $scopes = @(Get-LocalScope $RemoteScope | Select-Object -Unique)
    $scopes = $scopes -join ','
    $localIPs = @(Get-WmiObject Win32_NetworkAdapterConfiguration -Filter 'IPEnabled=True' |
        ForEach-Object { $_.IPAddress } | Where-Object { $_ -match '^\d+(\.\d+){3}$' -and $_ -notmatch '^(169\.254\.|127\.)' } |
        Select-Object -Unique)
    if (!$BindAddress -and $localIPs.Count -eq 1) { $BindAddress = $localIPs[0] }
    if (!$BindAddress -and $HoldWindow) {
        Write-Host ('本机 IPv4 地址 ' + ($localIPs -join ', '))
        $BindAddress = Read-Host '请输入浏览器访问的 Win7 IPv4'
    }
    $BindAddress = Read-IPv4 $BindAddress
    if ($localIPs -notcontains $BindAddress) { throw '采集 IP 没有配置在本机。' }
    if (!$SerialPort -and $HoldWindow) {
        Write-Host ('本机可用串口 ' + ([IO.Ports.SerialPort]::GetPortNames() -join ', '))
        $SerialPort = Read-Host '采集串口，直接回车使用 COM1'
    }
    if (!$SerialPort) { $SerialPort = 'COM1' }
    $SerialPort = $SerialPort.Trim().ToUpperInvariant()
    if ($SerialPort -notmatch '^COM[1-9][0-9]*$') { throw '串口名称无效。' }
    if (!$existing) {
        if (!$ProfilePath) { $ProfilePath = Join-Path $package 'BOCON-RTU.json' }
        $profile = [IO.File]::ReadAllText($ProfilePath).Trim()
        $settings = $json.DeserializeObject($profile)
        if (!$profile.StartsWith('{') -or !$settings.ContainsKey('Points')) { throw '仪表配置缺少寄存器点表。' }
        foreach ($field in @('BindAddress','Port','SerialPort','UseHttps','DashboardEnabled','TokenFile','DatabaseFile','AlarmSettingsFile')) {
            if ($settings.ContainsKey($field)) { throw "仪表配置中不能预设 $field" }
        }
        $hostSettings = '{{"BindAddress":"{0}","Port":{1},"SerialPort":"{2}","UseHttps":false,"DashboardEnabled":true,"DatabaseFile":"measurements.sqlite3",'
        $configText = ($hostSettings -f $BindAddress, $Port, $SerialPort) + $profile.Substring(1)
    }

    $addressPort = "$($BindAddress):$Port"
    $url = "http://$addressPort/"
    $deployment = $json.DeserializeObject($configText)
    $requiredFields = @()
    if ($deployment['Dashboard']) {
        $dashboard = $deployment['Dashboard']
        $requiredFields = @($dashboard['HourlyField'],$dashboard['EmissionFlow'] | Where-Object { $_ } | Select-Object -Unique)
    } elseif ($deployment['Points'].ContainsKey('nmhcStandard') -and $deployment['Points'].ContainsKey('flow')) {
        $requiredFields = @('nmhcStandard','flow')
    }
    $staged = [IO.Path]::GetTempFileName()
    $packagedProgram = Join-Path $package 'SerialCollector.exe'
    try {
        [IO.File]::WriteAllText($staged, $configText, [Text.Encoding]::UTF8)
        [void](Invoke-Native $packagedProgram @('--check',$staged))
        $scheduler = New-Object -ComObject 'Schedule.Service'
        $scheduler.Connect()
        $folder = $scheduler.GetFolder('\')
        $legacyTask = @($folder.GetTasks(1) | Where-Object { $_.Name -ieq $ServiceName -and $_.Enabled })
        if ($legacyTask.Count) { throw '此名称已有任务计划版，需要迁移后才能启用 Windows 服务版。' }
        $imagePath = '"' + $program + '" --service "' + $configPath + '" ' + $ServiceName
        $service = Get-WmiObject Win32_Service -Filter ('Name="' + $ServiceName + '"')
        if ($service -and (!$existing -or $service.PathName -ine $imagePath -or $service.StartMode -eq 'Disabled')) {
            throw '已存在另一同名服务，或服务处于禁用状态。'
        }
        $reservation = Invoke-Native $netsh @('http','show','urlacl',"url=$url") -Optional
        $hasReservation = $reservation -match [regex]::Escape($url)
        if ($hasReservation -and (!$existing -or $reservation -notmatch 'D:\(A;;GX;;;SY\)')) {
            throw "网页地址 $url 已被其他程序保留。"
        }
        $running = $service -and $service.State -eq 'Running'
        if (!$running -and (Test-Listener $BindAddress $Port)) { throw "端口 $addressPort 正由其他程序使用。" }
        Write-Host "网页地址 $url"
        Write-Host "采集串口 $SerialPort"
        Write-Host "浏览器来源 $scopes"
        if ($CheckOnly) { Write-Host '预检通过。'; return }

        if (!$running) {
            $probe = $json.DeserializeObject((Invoke-Native $packagedProgram @('--probe',$staged)).Trim())
            if (!(Test-InstrumentReadings $probe['values'] $deployment['Points'] $requiredFields)) {
                throw '未读到配置所需的实时点位，请核对串口和仪表寄存器。'
            }
        }
        foreach ($name in $payload) {
            $destination = Join-Path $InstallDir $name
            if ((Test-Path -LiteralPath $destination) -and (Get-Digest $destination) -ne (Get-Digest (Join-Path $package $name))) {
                throw "已有不同版本的 $name，请先备份并安排升级。"
            }
        }
        if (!(Test-Path -LiteralPath $InstallDir)) { New-Item -ItemType Directory -Path $InstallDir | Out-Null }
        Set-PrivateDirectory $InstallDir
        [IO.File]::WriteAllText($scopePath, $scopes, [Text.Encoding]::ASCII)
        if (!$existing) { [IO.File]::Copy($staged, $configPath) }
        foreach ($name in $payload) {
            $destination = Join-Path $InstallDir $name
            if (!(Test-Path -LiteralPath $destination)) { Copy-Item -LiteralPath (Join-Path $package $name) -Destination $destination }
        }
        if (!$hasReservation) { [void](Invoke-Native $netsh @('http','add','urlacl',"url=$url",'sddl=D:(A;;GX;;;SY)')) }
        $ruleName = "CEMS Integrated $addressPort"
        $rule = Invoke-Native $netsh @('advfirewall','firewall','show','rule',"name=$ruleName") -Optional
        if ($rule -notmatch [regex]::Escape($ruleName)) {
            [void](Invoke-Native $netsh @('advfirewall','firewall','add','rule',"name=$ruleName",'dir=in','action=allow','protocol=TCP',
                "localip=$BindAddress","localport=$Port","remoteip=$scopes",'profile=any'))
        }
        if (!$service) { Install-WindowsService $ServiceName $imagePath }
        if (!$running) { Start-Service -Name $ServiceName }
        for ($attempt = 0; $attempt -lt 10; $attempt++) {
            try {
                $page = Read-Dashboard ($url + 'api/live')
                $status = $json.DeserializeObject($page)
                if ($status['sampledAt'] -and $status['status'] -ne 'offline' -and
                    (Test-InstrumentReadings $status['values'] $deployment['Points'] $requiredFields)) {
                    Write-Host "采集和网页均已启动。电脑或手机打开 $url" -ForegroundColor Green
                    Write-Host "程序和 SQLite 目录 $InstallDir"
                    $operator = [Security.Principal.WindowsIdentity]::GetCurrent()
                    if (!$operator.IsSystem) {
                        . (Join-Path $package 'Install-Tray.ps1')
                        Install-CemsTray -UserSid $operator.User.Value -TaskName ($ServiceName + '-Tray') -BoardUrl $url `
                            -ConfigPath $configPath -ServiceName $ServiceName
                        Write-Host 'Windows 通知区域已配置 CEMS 图标，可右键打开看板或修改采集参数。'
                    }
                    return
                }
            } catch [Net.WebException] { }
            Start-Sleep -Milliseconds 750
        }
        throw 'Windows 服务已配置，但未读到实时数据。请核对串口、仪表和服务状态，再运行安装程序检查。'
    } finally { Remove-Item -LiteralPath $staged }
}

try {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) -and !$CheckOnly) {
        if (!$HoldWindow -or $BindAddress -or $SerialPort -or $InstallDir -or $ProfilePath -or $portExplicit -or
            $scopeExplicit -or $ServiceName -ne 'CEMS-Integrated') { throw '带自定义参数时，请在管理员 PowerShell 中运行。' }
        $arguments = '-NoLogo -NoProfile -ExecutionPolicy Bypass -File "' + $scriptPath + '" -HoldWindow'
        $elevated = Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') -ArgumentList $arguments -Verb RunAs -Wait -PassThru
        exit $elevated.ExitCode
    }
    Install-Collector
} catch {
    Write-Host $_.Exception.Message -ForegroundColor Red
    Write-Host ('安装脚本行号 ' + $_.InvocationInfo.ScriptLineNumber)
    $exitCode = 1
}
if ($HoldWindow) { [void](Read-Host '按回车关闭窗口') }
exit $exitCode
