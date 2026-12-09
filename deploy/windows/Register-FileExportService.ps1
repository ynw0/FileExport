[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)] [ValidateSet('Api', 'Scan', 'Station')] [string] $Mode,
    [Parameter(Mandatory)] [string] $Executable,
    [PSCredential] $ServiceCredential,
    [string] $StationData
)
$ErrorActionPreference = 'Stop'
$file = Get-Item -LiteralPath $Executable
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
if ($PSCmdlet.ShouldProcess($name, '注册服务')) {
    if ($Mode -eq 'Station') {
        if ([string]::IsNullOrWhiteSpace($StationData) -or ![IO.Path]::IsPathFullyQualified($StationData) -or
            (Test-Path -LiteralPath $StationData)) {
            throw '请为输出服务指定受保护父目录下新的绝对数据目录。'
        }
        # 虚拟账户以服务名为身份，设备 SDDL 和数据 ACL 授予同一主体。
        $account = 'NT SERVICE\FileExportStation'
        & sc.exe create $name "binPath= $binaryPath" 'start= demand' "obj= $account"
        if ($LASTEXITCODE -ne 0) { throw '注册输出服务失败。' }
        $sid = [System.Security.Principal.NTAccount]::new($account).Translate([System.Security.Principal.SecurityIdentifier])
        $acl = [System.Security.AccessControl.DirectorySecurity]::new()
        $acl.SetAccessRuleProtection($true, $false)
        foreach ($identity in @($sid, [System.Security.Principal.SecurityIdentifier]::new('S-1-5-18'),
            [System.Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))) {
            $rule = [System.Security.AccessControl.FileSystemAccessRule]::new(
                $identity, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
            $acl.AddAccessRule($rule)
        }
        [System.IO.FileSystemAclExtensions]::Create([IO.DirectoryInfo]::new($StationData), $acl)
    }
    else {
        if ($null -eq $ServiceCredential) { throw '请提供已授予服务登录权限的独立账号。' }
        New-Service -Name $name -BinaryPathName $binaryPath -Credential $ServiceCredential -StartupType Automatic
    }
}
