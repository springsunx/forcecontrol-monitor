function Install-CemsTray(
    [string]$UserSid,
    [string]$TaskName,
    [string]$BoardUrl,
    [string]$ConfigPath,
    [string]$ServiceName
) {
    if ($UserSid -notmatch '^S-') {
        $account = New-Object Security.Principal.NTAccount($UserSid)
        $UserSid = $account.Translate([Security.Principal.SecurityIdentifier]).Value
    }
    if ($UserSid -notmatch '^S-1-5-21(-\d+){4}$' -or $TaskName -notmatch '^[A-Za-z0-9_-]+$' -or
        $ServiceName -notmatch '^[A-Za-z0-9_-]{1,64}$' -or !$BoardUrl.StartsWith('http://')) { throw 'Invalid CEMS tray registration.' }
    $directory = Split-Path -Parent $ConfigPath
    $program = Join-Path $directory 'SerialCollector.exe'
    $options = Join-Path $directory 'tray.json'
    $arguments = '--tray "' + $options + '"'
    $scheduler = New-Object -ComObject 'Schedule.Service'
    $scheduler.Connect()
    $folder = $scheduler.GetFolder('\')
    $task = $null
    foreach ($entry in $folder.GetTasks(1)) { if ($entry.Name -ieq $TaskName) { $task = $entry; break } }
    if ($task -and ($task.Definition.Actions.Count -ne 1 -or $task.Definition.Actions.Item(1).Path -ine $program -or
        $task.Definition.Actions.Item(1).Arguments -ne $arguments -or !$task.Enabled)) {
        throw 'A different or disabled task already uses the tray task name.'
    }
    $configured = '{{"BoardUrl":"{0}","ConfigPath":"{1}","ServiceName":"{2}"}}' -f $BoardUrl,$ConfigPath.Replace('\','\\'),$ServiceName
    if (!(Test-Path -LiteralPath $options) -or [IO.File]::ReadAllText($options) -ne $configured) {
        [IO.File]::WriteAllText($options,$configured,[Text.Encoding]::UTF8)
    }
    $who = New-Object Security.Principal.SecurityIdentifier($UserSid)
    $read = New-Object Security.AccessControl.FileSystemAccessRule($who,'ReadAndExecute','Allow')
    $directoryAcl = [IO.Directory]::GetAccessControl($directory)
    $directoryAcl.SetAccessRule($read)
    [IO.Directory]::SetAccessControl($directory,$directoryAcl)
    foreach ($path in @($program,$options)) {
        $acl = [IO.File]::GetAccessControl($path)
        $acl.SetAccessRule($read)
        [IO.File]::SetAccessControl($path,$acl)
    }
    if (!$task) {
        $definition = $scheduler.NewTask(0)
        $definition.RegistrationInfo.Description = 'CEMS Windows service tray and configuration'
        $definition.Principal.UserId = $UserSid
        $definition.Principal.LogonType = 3
        $definition.Principal.RunLevel = 0
        $definition.Settings.MultipleInstances = 2
        $definition.Settings.ExecutionTimeLimit = 'PT0S'
        $definition.Settings.DisallowStartIfOnBatteries = $false
        $definition.Settings.StopIfGoingOnBatteries = $false
        $logon = $definition.Triggers.Create(9)
        $logon.UserId = $UserSid
        $action = $definition.Actions.Create(0)
        $action.Path = $program
        $action.Arguments = $arguments
        $action.WorkingDirectory = $directory
        $task = $folder.RegisterTaskDefinition($TaskName,$definition,2,$UserSid,$null,3)
    }
    if ($task.GetInstances(0).Count -eq 0) {
        try { [void]$task.Run($null) }
        catch { Write-Host 'The tray will start when this Windows account logs in.' }
    }
}
