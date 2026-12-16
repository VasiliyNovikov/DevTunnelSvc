#requires -Version 5.1
[CmdletBinding(DefaultParameterSetName = 'Install')]
param(
    [Parameter(Mandatory)] [string] $OwnerSid,
    [Parameter(Mandatory, ParameterSetName = 'Install')]
    [Parameter(Mandatory, ParameterSetName = 'Remove')] [string] $UserExecutable,
    [Parameter(Mandatory, ParameterSetName = 'AppBroker')] [switch] $AppBroker,
    [Parameter(ParameterSetName = 'Install')] [string] $PackagePath,
    [Parameter(ParameterSetName = 'Install')] [string] $Sha256,
    [Parameter(Mandatory, ParameterSetName = 'Remove')] [switch] $Remove
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$env:PSModulePath = "$PSHOME\Modules"
$admin = [Security.Principal.WindowsBuiltInRole]::Administrator
if (![Environment]::Is64BitProcess -or !([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole($admin)) {
    throw 'Service registration requires an elevated 64-bit Windows PowerShell process.'
}
$sidType = [Security.Principal.SecurityIdentifier]
$sid = [Security.Principal.SecurityIdentifier]::new($OwnerSid)
if (!$sid.IsAccountSid() -and !$sid.Value.StartsWith('S-1-12-1-')) { throw 'Specify the Windows user who will control the service.' }
$Account = $sid.Translate([Security.Principal.NTAccount]).Value
$name = 'DevTunnelSvc-' + $sid.Value
$virtual = "NT SERVICE\$name"
$key = "HKLM:\SYSTEM\CurrentControlSet\Services\$name"
$base = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'DevTunnelSvc'
$sc = Join-Path ([Environment]::SystemDirectory) 'sc.exe'

function Invoke-ServiceConfig([string[]] $Arguments) {
    & $sc @Arguments | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Service configuration '$($Arguments[0])' failed (Win32 $LASTEXITCODE)." }
}

function Assert-ProtectedDirectory([string] $Path) {
    if (([IO.File]::GetAttributes($Path) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "Refusing a linked directory: $Path" }
    $acl = Get-Acl -LiteralPath $Path
    $trusted = @('S-1-5-18', 'S-1-5-32-544', ([Security.Principal.NTAccount]'NT SERVICE\TrustedInstaller').Translate($sidType).Value)
    if ($trusted -notcontains $acl.GetOwner($sidType).Value) { throw "The installation directory must have a trusted owner: $Path" }
    $descriptor = [Security.AccessControl.RawSecurityDescriptor]::new($acl.GetSecurityDescriptorBinaryForm(), 0)
    if ($null -eq $descriptor.DiscretionaryAcl) { throw "Missing installation ACL: $Path" }
    foreach ($rule in $acl.GetAccessRules($true, $true, $sidType)) {
        if ($rule.AccessControlType -eq 'Allow' -and !($rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) -and
            ($rule.FileSystemRights -band 0x500D0156) -and $trusted -notcontains $rule.IdentityReference.Value) {
            throw "Non-administrators must not be able to modify the installation root: $Path"
        }
    }
}

function Set-InstanceAccess([string] $Path, [string] $Rules) {
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetSecurityDescriptorSddlForm('O:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)' + $Rules,
        [Security.AccessControl.AccessControlSections]'Owner,Access')
    Set-Acl -LiteralPath $Path -AclObject $acl
}

function Get-ReleaseAsset {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    $arch = switch ((Get-CimInstance Win32_Processor -Property Architecture | Select-Object -First 1).Architecture) {
        9 { 'x64' }; 12 { 'arm64' }; default { throw 'Expected x64 or Arm64 Windows.' }
    }
    $assetName = "devtunnelsvc-win-$arch.zip"
    $repo = 'VasiliyNovikov/DevTunnelSvc'
    $release = Invoke-RestMethod -UseBasicParsing -TimeoutSec 30 -Uri "https://api.github.com/repos/$repo/releases/latest"
    if ($release.draft -ne $false -or $release.prerelease -ne $false -or $release.tag_name -cnotmatch '\Av(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*)){2}\z') {
        throw 'Expected a stable GitHub release.'
    }
    $asset = @($release.assets | Where-Object { $_.name -ceq $assetName })
    if ($asset.Count -ne 1 -or $asset[0].state -ne 'uploaded' -or $asset[0].digest -cnotmatch '\Asha256:[0-9a-f]{64}\z' -or
        $asset[0].size -le 0 -or $asset[0].size -gt 256MB) { throw "Missing verified metadata for $assetName." }
    return @{ Uri = "https://github.com/$repo/releases/download/$($release.tag_name)/$assetName"
        Tag = $release.tag_name; Size = $asset[0].size; Hash = $asset[0].digest.Substring(7) }
}

function Install-VerifiedImage([string] $Directory, [string] $Image, [hashtable] $Asset) {
    $zipPath = Join-Path $Directory 'payload.zip'
    try {
        if ($PackagePath) {
            if ($Sha256 -notmatch '\A[0-9a-fA-F]{64}\z') { throw 'An offline package requires its trusted SHA-256 digest.' }
            [IO.File]::Copy([IO.Path]::GetFullPath($PackagePath), $zipPath)
            $digest = $Sha256
        } else {
            if ($Sha256) { throw 'Specify -PackagePath with -Sha256.' }
            if (!$Asset) { $Asset = Get-ReleaseAsset }
            Invoke-WebRequest -UseBasicParsing -TimeoutSec 300 -Uri $Asset.Uri -OutFile $zipPath
            if ([IO.FileInfo]::new($zipPath).Length -ne $Asset.Size) { throw 'Release size mismatch.' }
            $digest = $Asset.Hash
        }
        if ([IO.FileInfo]::new($zipPath).Length -gt 256MB -or (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash -ine $digest) {
            throw 'Windows release package failed SHA-256 or size verification.'
        }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $zip = [IO.Compression.ZipFile]::OpenRead($zipPath)
        try {
            if ($zip.Entries.Count -ne 1 -or $zip.Entries[0].FullName -cne 'devtunnelsvc.exe' -or
                $zip.Entries[0].Length -le 0 -or $zip.Entries[0].Length -gt 256MB) { throw 'Expected one devtunnelsvc.exe in the release ZIP.' }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.Entries[0], $Image)
        } finally { $zip.Dispose() }
    } finally { [IO.File]::Delete($zipPath) }
}

function Initialize-Root {
    if (![IO.Directory]::Exists($base)) {
        New-Item -ItemType Directory -Path $base | Out-Null
        Set-InstanceAccess $base '(A;OICI;GRGX;;;BU)'
    }
    Assert-ProtectedDirectory $base
}

if ($AppBroker) {
    # Never execute a per-user bundle elevated, including its lazy native/managed extraction.
    if ([Security.Principal.WindowsIdentity]::GetCurrent().User -ne $sid) {
        throw 'Use the administrator token of the signed-in account for elevated apps.'
    }
    Initialize-Root
    $private = Join-Path $base ('app-host-' + $sid.Value)
    if (![IO.Directory]::Exists($private)) {
        New-Item -ItemType Directory -Path $private | Out-Null
        Set-InstanceAccess $private ''
    }
    Assert-ProtectedDirectory $private
    $asset = Get-ReleaseAsset
    $version = Join-Path $private $asset.Tag
    $image = Join-Path $version 'devtunnelsvc.exe'
    if (![IO.File]::Exists($image)) {
        $stage = Join-Path $private ([guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $stage | Out-Null
        $payload = Join-Path $stage 'devtunnelsvc.exe'
        try {
            Install-VerifiedImage $stage $payload $asset
            [IO.Directory]::Move($stage, $version)
        } finally {
            if ([IO.Directory]::Exists($stage)) {
                [IO.File]::Delete($payload)
                [IO.Directory]::Delete($stage)
            }
        }
    }
    Assert-ProtectedDirectory $version
    Assert-ProtectedDirectory $image
    $scratch = [IO.Directory]::CreateDirectory((Join-Path $private 'helper-temp')).FullName
    Assert-ProtectedDirectory $scratch
    $start = [Diagnostics.ProcessStartInfo]::new($image, '__app-broker')
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WorkingDirectory = $version
    $start.EnvironmentVariables.Clear()
    $system = [Environment]::SystemDirectory
    $windows = [Environment]::GetFolderPath('Windows')
    $start.EnvironmentVariables['SystemRoot'] = $windows
    $start.EnvironmentVariables['windir'] = $windows
    $start.EnvironmentVariables['PATH'] = "$system;$windows;$PSHOME"
    $start.EnvironmentVariables['TEMP'] = $scratch
    $start.EnvironmentVariables['TMP'] = $scratch
    $start.EnvironmentVariables['DOTNET_BUNDLE_EXTRACT_BASE_DIR'] = Join-Path $private 'bundles'
    $child = [Diagnostics.Process]::Start($start)
    $child.Dispose()
    return
}

if ($Remove) {
    $existing = Get-ItemProperty -LiteralPath $key
    $expectedImage = '"' + (Join-Path $existing.DevTunnelSvcHome 'app\devtunnelsvc.exe') + '" __managed-scm ' + $sid.Value
    if ($existing.ObjectName -ine $virtual -or $existing.ImagePath -ine $expectedImage -or $existing.DevTunnelSvcWorker -ine $UserExecutable) {
        throw 'Not this managed-identity registration.'
    }
    $service = Get-Service -Name $name
    try {
        if ($service.Status -ne 'Stopped') {
            if ($service.Status -ne 'StopPending') { Invoke-ServiceConfig @('stop', $name) }
            $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
        }
    } finally { $service.Dispose() }
    Invoke-ServiceConfig @('delete', $name)
    $timeout = [Diagnostics.Stopwatch]::StartNew()
    while (Test-Path -LiteralPath $key) {
        if ($timeout.Elapsed.TotalSeconds -gt 30) { throw 'Windows has not finished removing the service. Close Services and retry.' }
        Start-Sleep -Milliseconds 100
    }
    return
}

if (Test-Path -LiteralPath $key) { throw "Service $name already exists; it was not changed." }
if ($UserExecutable -notmatch '^[A-Za-z]:\\' -or $UserExecutable -match '[\x00-\x1f"]') { throw 'Specify a fully qualified local client path.' }
$client = [IO.Path]::GetFullPath($UserExecutable)
if ([IO.Path]::GetFileName($client) -ine 'devtunnelsvc.exe' -or ![IO.File]::Exists($client)) { throw 'Specify the installed per-user devtunnelsvc.exe.' }
Initialize-Root
# Never stage elevated writes in a directory that an earlier service could have modified.
$root = Join-Path $base ('instance-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
Set-InstanceAccess $root ''
$app = [IO.Directory]::CreateDirectory((Join-Path $root 'app')).FullName
$data = [IO.Directory]::CreateDirectory((Join-Path $root 'data')).FullName
$exe = Join-Path $app 'devtunnelsvc.exe'
Install-VerifiedImage $root $exe
[IO.File]::WriteAllText((Join-Path $data 'import-mappings.once'), '')
$image = "`"$exe`" __managed-scm $($sid.Value)"
# Register disabled first. sc config supplies a NULL password for the virtual account.
$localService = [Management.Automation.PSCredential]::new('NT AUTHORITY\LocalService', [Security.SecureString]::new())
New-Service -Name $name -DisplayName "DevTunnelSvc ($Account)" -BinaryPathName $image -Credential $localService -StartupType Disabled | Out-Null
try {
    Invoke-ServiceConfig @('config', $name, 'obj=', $virtual)
    Invoke-ServiceConfig @('sidtype', $name, 'unrestricted')
    Invoke-ServiceConfig @('privs', $name, 'SeChangeNotifyPrivilege')
    $serviceSid = ([Security.Principal.NTAccount]$virtual).Translate($sidType).Value
    $modify = "(A;OICI;0x1301bf;;;$serviceSid)"
    Set-InstanceAccess $data $modify
    Set-InstanceAccess $app ($modify + "(A;OICI;GRGX;;;$($sid.Value))")
    Set-InstanceAccess $root "(A;;GRGX;;;$serviceSid)(A;;GRGX;;;$($sid.Value))"
    New-ItemProperty -LiteralPath $key -Name DevTunnelSvcWorker -PropertyType String -Value $client | Out-Null
    New-ItemProperty -LiteralPath $key -Name DevTunnelSvcHome -PropertyType String -Value $root | Out-Null
    New-ItemProperty -LiteralPath $key -Name Environment -PropertyType MultiString -Value @("DOTNET_BUNDLE_EXTRACT_BASE_DIR=$data\bundles") | Out-Null
    Invoke-ServiceConfig @('sdset', $name, "D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;CCLCRPWPRC;;;$($sid.Value))(A;;CCLCRPWPRC;;;$serviceSid)")
    Set-Service -Name $name -StartupType Automatic
} catch {
    Invoke-ServiceConfig @('delete', $name)
    throw
}
