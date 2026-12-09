[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)] [ValidateSet('Api', 'Scan', 'Station')] [string] $Mode,
    [Parameter(Mandatory)] [string] $Executable,
    [PSCredential] $ServiceCredential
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
        # 输出客户端使用 LocalService 的管道主体核对本机服务身份。
        & sc.exe create $name "binPath= $binaryPath" 'start= auto' 'obj= NT AUTHORITY\LocalService'
        if ($LASTEXITCODE -ne 0) { throw '注册输出服务失败。' }
    }
    else {
        if ($null -eq $ServiceCredential) { throw '请提供已授予服务登录权限的独立账号。' }
        New-Service -Name $name -BinaryPathName $binaryPath -Credential $ServiceCredential -StartupType Automatic
    }
}
