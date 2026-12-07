#requires -Version 5.1
[CmdletBinding(DefaultParameterSetName = 'Install')]
param(
    [Parameter(Mandatory)] [string] $Account,
    [Parameter(Mandatory, ParameterSetName = 'Install')] [string] $UserExecutable,
    [Parameter(Mandatory, ParameterSetName = 'Remove')] [switch] $Remove
)

$ErrorActionPreference = 'Stop'
$admin = [Security.Principal.WindowsBuiltInRole]::Administrator
if (![Environment]::Is64BitProcess -or !([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole($admin)) {
    throw 'Run this installer from a native 64-bit administrator PowerShell.'
}
$sidType = [Security.Principal.SecurityIdentifier]
$sid = ([Security.Principal.NTAccount]$Account).Translate($sidType)
if (!$sid.IsAccountSid() -and !$sid.Value.StartsWith('S-1-12-1-')) { throw 'Specify the Windows user who will use the CLI and tray, not a built-in service account.' }
$name = 'DevTunnelSvc-' + $sid.Value
$key = "HKLM:\SYSTEM\CurrentControlSet\Services\$name"
$bootDir = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'DevTunnelSvc'
$boot = Join-Path $bootDir 'devtunnelsvc.exe'
$image = "`"$boot`" __scm $($sid.Value)"
$sc = Join-Path ([Environment]::SystemDirectory) 'sc.exe'

function Invoke-ServiceConfig([string[]] $Arguments) {
    & $sc @Arguments | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Service configuration '$($Arguments[0])' failed (Win32 $LASTEXITCODE)." }
}

function Assert-ProtectedImage([string] $Path) {
    if (![IO.File]::Exists($boot)) { throw "Extract a trusted release to $boot before registering the service." }
    if (([IO.File]::GetAttributes($Path) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "Refusing a linked launcher: $Path" }
    $acl = Get-Acl -LiteralPath $Path
    $descriptor = [Security.AccessControl.RawSecurityDescriptor]::new($acl.GetSecurityDescriptorBinaryForm(), 0)
    if ($null -eq $descriptor.DiscretionaryAcl) { throw "The boot launcher requires a protected ACL: $Path" }
    $trusted = @('S-1-5-18', 'S-1-5-32-544', ([Security.Principal.NTAccount]'NT SERVICE\TrustedInstaller').Translate($sidType).Value)
    if ($trusted -notcontains $acl.GetOwner($sidType).Value) { throw "The launcher must be owned by Administrators, SYSTEM or TrustedInstaller: $Path" }
    foreach ($rule in $acl.GetAccessRules($true, $true, $sidType)) {
        if ($rule.AccessControlType -eq 'Allow' -and !($rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) -and
            ($rule.FileSystemRights -band 0x500D0156) -and $trusted -notcontains $rule.IdentityReference.Value) {
            throw "Non-administrators must not be able to modify the boot launcher: $Path"
        }
    }
}

function Get-OwnedTask([string] $TaskName) {
    try { $registered = $folder.GetTask($TaskName) }
    catch {
        if ($_.Exception.GetBaseException().HResult -eq -2147024894) { return } # Already removed (ERROR_FILE_NOT_FOUND).
        throw
    }
    if ($registered.Definition.RegistrationInfo.Source -cne $name) { throw "Refusing to remove unrelated task $TaskName." }
    if ($registered.State -in 2,4) { throw "Task $TaskName is still queued or running. Wait for it to finish before removal." }
    return $TaskName
}

$scheduler = New-Object -ComObject 'Schedule.Service'
$scheduler.Connect()
$folder = $scheduler.GetFolder('\')
if ($Remove) {
    $existing = Get-ItemProperty -LiteralPath $key
    if ($existing.ImagePath -ine $image -or !$existing.DevTunnelSvcWorker) { throw 'Not this Windows Service installation.' }
    if ((Get-Service -Name $name).Status -ne 'Stopped') { throw 'Run devtunnelsvc stop before removing its Windows Service.' }
    $owned = @(Get-OwnedTask "$name-Update"; Get-OwnedTask $name)
    foreach ($taskName in $owned) { $folder.DeleteTask($taskName, 0) }
    Invoke-ServiceConfig @('delete', $name)
    Write-Output "Removed $name. Sign-in and mappings were not changed. Run 'devtunnelsvc install' as the user to restore sign-in startup."
    return
}

Assert-ProtectedImage $bootDir
Assert-ProtectedImage $boot
if (Test-Path -LiteralPath $key) { throw "Service $name already exists; it was not changed." }
if ($UserExecutable -notmatch '^[A-Za-z]:\\' -or $UserExecutable -match '[\x00-\x1f"]') { throw 'Specify a fully qualified local executable path.' }
$worker = [IO.Path]::GetFullPath($UserExecutable)
if ($worker -ieq $boot -or [IO.Path]::GetFileName($worker) -ine 'devtunnelsvc.exe' -or ![IO.File]::Exists($worker)) {
    throw 'Specify the existing, separately installed per-user devtunnelsvc.exe (not the protected launcher).'
}
$credential = Get-Credential -UserName $sid.Translate([Security.Principal.NTAccount]).Value -Message 'Windows stores this password for the non-elevated boot task. Enter the account password, not a PIN.'
if (!$credential -or ([Security.Principal.NTAccount]$credential.UserName).Translate($sidType) -ne $sid) { throw 'Registration was cancelled or the account changed.' }

function Get-WorkerArguments([string] $Mode) {
    # Fail closed if policy doesn't provide a filtered token. Keep the user path out
    # of shell syntax and Task Scheduler substitutions, including after a rename.
    $guard = 'if (([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { exit 5 }; '
    $lookup = '$w = [Microsoft.Win32.Registry]::GetValue(''HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\' + $name + ''',''DevTunnelSvcWorker'',$null); '
    return '-NoProfile -NonInteractive -Command "' + $guard + $lookup + 'if (!$w) { exit 2 }; & $w ' + $Mode + '; exit $LASTEXITCODE"'
}

function Register-WorkerTask([string] $TaskName, [string] $Mode, [string] $RunnerSid) {
    $task = $scheduler.NewTask(0)
    $task.RegistrationInfo.Source = $name
    $task.Principal.UserId = $sid.Value
    $task.Principal.RunLevel = 0 # TASK_RUNLEVEL_LUA, including for members of Administrators.
    $task.Settings.ExecutionTimeLimit = 'PT0S'
    $task.Settings.DisallowStartIfOnBatteries = $false
    $task.Settings.StopIfGoingOnBatteries = $false
    # A restarted service needn't wait for the old task wrapper to exit.
    $task.Settings.MultipleInstances = if ($Mode -eq '__tunnel-worker') { 0 } else { 2 }
    $action = $task.Actions.Create(0)
    $action.Path = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
    $action.Arguments = Get-WorkerArguments $Mode
    # Create only; don't grant the task principal a configuration ACE. The
    # account password goes directly to Task Scheduler and never appears in argv.
    $acl = "O:BAG:SYD:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGX;;;$RunnerSid)"
    $null = $folder.RegisterTaskDefinition($TaskName, $task, 0x12, $credential.UserName, $credential.GetNetworkCredential().Password, 1, $acl)
}

function Get-LauncherSid {
    return ([Security.Principal.NTAccount]"NT SERVICE\$name").Translate($sidType).Value
}

function Install-BootService {
    $localService = [Management.Automation.PSCredential]::new('NT AUTHORITY\LocalService', [Security.SecureString]::new())
    New-Service -Name $name -DisplayName "DevTunnelSvc ($Account)" -BinaryPathName $image -Credential $localService -DependsOn Schedule -StartupType Disabled | Out-Null
    $taskCreated = $false
    $updateCreated = $false
    try {
        Invoke-ServiceConfig @('sidtype', $name, 'unrestricted')
        Invoke-ServiceConfig @('privs', $name, 'SeChangeNotifyPrivilege')
        Register-WorkerTask $name '__tunnel-worker' (Get-LauncherSid)
        $taskCreated = $true
        Register-WorkerTask "$name-Update" '__scheduled-update' $sid.Value
        $updateCreated = $true
        New-ItemProperty -LiteralPath $key -Name DevTunnelSvcWorker -PropertyType String -Value $worker | Out-Null
        $cache = Join-Path ([Environment]::GetFolderPath('Windows')) 'ServiceProfiles\LocalService\AppData\Local\DevTunnelSvc\bundles'
        New-ItemProperty -LiteralPath $key -Name Environment -PropertyType MultiString -Value @("DOTNET_BUNDLE_EXTRACT_BASE_DIR=$cache") | Out-Null
        # The user may query/start/stop, not reconfigure a machine service.
        Invoke-ServiceConfig @('sdset', $name, "D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;CCLCRPWPRC;;;$($sid.Value))")
        Set-Service -Name $name -StartupType Automatic
    } catch {
        if ($updateCreated) { $folder.DeleteTask("$name-Update", 0) }
        if ($taskCreated) { $folder.DeleteTask($name, 0) }
        Invoke-ServiceConfig @('delete', $name)
        throw
    }
}
Install-BootService
Write-Output "Registered $name. As $Account, run: devtunnelsvc install; devtunnelsvc start; devtunnelsvc tray"
