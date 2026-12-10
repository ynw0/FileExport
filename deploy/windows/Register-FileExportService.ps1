[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)] [ValidateSet('Api', 'Scan', 'Station')] [string] $Mode,
    [Parameter(Mandatory)] [string] $Executable,
    [PSCredential] $ServiceCredential,
    [string] $StationData
)
$ErrorActionPreference = 'Stop'
$file = Get-Item -LiteralPath $Executable -Force
if ($file.PSIsContainer -or $file.Extension -ne '.exe' -or $file.Name -ne $(if ($Mode -eq 'Station') { 'StationService.exe' } else { 'Server.exe' })) {
    throw '请提供发布目录内相应的服务可执行文件。'
}
$name = switch ($Mode) {
    'Api' { 'FileExportApi' }
    'Scan' { 'FileExportScan' }
    'Station' { 'FileExportStation' }
}
if (Get-Service -Name $name -ErrorAction SilentlyContinue) { throw "服务 $name 已存在。" }
$binaryPath = '"' + $file.FullName + '"'
if ($Mode -eq 'Scan') { $binaryPath += ' scan' }

function Assert-StationProgramTree {
    param([System.IO.FileInfo] $EntryPoint)

    if ([System.IO.DriveInfo]::new($EntryPoint.Directory.Root.FullName).DriveType -ne 'Fixed') {
        throw '输出服务程序须位于本机固定存储。'
    }
    $sidType = [System.Security.Principal.SecurityIdentifier]
    $trustedOwners = @('S-1-5-18', 'S-1-5-32-544',
        [System.Security.Principal.NTAccount]::new('NT SERVICE\TrustedInstaller').Translate($sidType).Value)
    $rights = [System.Security.AccessControl.FileSystemRights]
    # 祖先可被替换时，受保护的程序目录也能被重定向。
    $replaceAccess = [int]($rights::Delete -bor $rights::DeleteSubdirectoriesAndFiles -bor
        $rights::TakeOwnership -bor $rights::ChangePermissions) -bor 0x10000000
    $writeAccess = $replaceAccess -bor [int]($rights::Write -bor $rights::WriteAttributes) -bor 0x40000000

    function Assert-TrustedPath {
        param([System.IO.FileSystemInfo] $Item, [int] $Forbidden)
        if ($Item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
            throw "输出服务程序路径含链接：$($Item.FullName)"
        }
        $acl = Get-Acl -LiteralPath $Item.FullName
        $descriptor = [System.Security.AccessControl.RawSecurityDescriptor]::new($acl.GetSecurityDescriptorBinaryForm(), 0)
        if ($null -eq $descriptor.DiscretionaryAcl -or $acl.GetOwner($sidType).Value -notin $trustedOwners) {
            throw "输出服务程序路径由非受信身份所有：$($Item.FullName)"
        }
        foreach ($rule in $acl.GetAccessRules($true, $true, $sidType)) {
            if ($rule.AccessControlType -eq 'Allow' -and
                !($rule.PropagationFlags -band [System.Security.AccessControl.PropagationFlags]::InheritOnly) -and
                $rule.IdentityReference.Value -notin $trustedOwners -and
                ([int]$rule.FileSystemRights -band $Forbidden)) {
                throw "其他账号可以修改或替换输出服务程序路径：$($Item.FullName)"
            }
        }
    }

    for ($parent = $EntryPoint.Directory.Parent; $null -ne $parent; $parent = $parent.Parent) {
        Assert-TrustedPath -Item $parent -Forbidden $replaceAccess
    }
    $programRoot = $EntryPoint.Directory
    Assert-TrustedPath -Item $programRoot -Forbidden $writeAccess
    # 先核对当前项再枚举子目录，避免递归穿过未经验证的重解析点。
    $directories = [System.Collections.Generic.Stack[System.IO.DirectoryInfo]]::new()
    $directories.Push($programRoot)
    while ($directories.Count -ne 0) {
        $directory = $directories.Pop()
        foreach ($item in Get-ChildItem -LiteralPath $directory.FullName -Force) {
            Assert-TrustedPath -Item $item -Forbidden $writeAccess
            if ($item -is [System.IO.DirectoryInfo]) { $directories.Push($item) }
        }
    }
}

if ($PSCmdlet.ShouldProcess($name, '注册服务')) {
    if ($Mode -eq 'Station') {
        if ($StationData -notmatch '^[A-Za-z]:[\\/]' -or
            (Test-Path -LiteralPath $StationData) -or
            [System.IO.DriveInfo]::new([IO.Path]::GetPathRoot($StationData)).DriveType -ne 'Fixed') {
            throw '请为输出服务指定受保护父目录下新的绝对数据目录。'
        }
        Assert-StationProgramTree -EntryPoint $file
        & (Join-Path $PSScriptRoot 'Initialize-FileExportDiagnostics.ps1')
        & (Join-Path $PSScriptRoot 'Set-FileExportUsbPolicy.ps1')
        # 虚拟账户以服务名为身份，设备 SDDL 和数据 ACL 授予同一主体。
        $account = 'NT SERVICE\FileExportStation'
        . (Join-Path $PSScriptRoot 'ServiceRegistration.ps1')
        New-FileExportVirtualService -Name $name -BinaryPath $binaryPath
        $sid = [System.Security.Principal.NTAccount]::new($account).Translate([System.Security.Principal.SecurityIdentifier])
        $acl = [System.Security.AccessControl.DirectorySecurity]::new()
        $acl.SetAccessRuleProtection($true, $false)
        $administrators = [System.Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
        $acl.SetOwner($administrators)
        foreach ($identity in @($sid, [System.Security.Principal.SecurityIdentifier]::new('S-1-5-18'), $administrators)) {
            $rule = [System.Security.AccessControl.FileSystemAccessRule]::new(
                $identity, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
            $acl.AddAccessRule($rule)
        }
        $directory = New-Item -ItemType Directory -Path $StationData
        Set-Acl -LiteralPath $directory.FullName -AclObject $acl
        $provisioner = 'FileExportUsbProvisioner'
        if (Get-Service -Name $provisioner -ErrorAction SilentlyContinue) { throw "服务 $provisioner 已存在。" }
        New-Service -Name $provisioner -BinaryPathName ($binaryPath + ' --usb-provisioner') -StartupType Automatic | Out-Null
        Start-Service -Name $provisioner
    }
    else {
        if ($null -eq $ServiceCredential) { throw '请提供已授予服务登录权限的独立账号。' }
        New-Service -Name $name -BinaryPathName $binaryPath -Credential $ServiceCredential -StartupType Automatic
    }
}
