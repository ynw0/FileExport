[CmdletBinding()]
param([Parameter(Mandatory)][string]$AppDir,[switch]$KeepData,[switch]$DeactivateStation,[ValidateSet("VM","Client","Server")][string]$Edition="VM")
$ErrorActionPreference = 'Stop'
# Inno launches Windows PowerShell 5.1. Do not inherit PS7 module directories
# (for example from an automated installation), which can register incompatible type data.
$env:PSModulePath = (Join-Path $PSHOME 'Modules') + ';' + (Join-Path $env:ProgramFiles 'WindowsPowerShell\Modules')
$consoleEncoding = [Text.UTF8Encoding]::new($false)
$errorWriter = [IO.StreamWriter]::new([Console]::OpenStandardError(), $consoleEncoding, 1024, $true)
$errorWriter.AutoFlush = $true
[Console]::SetError($errorWriter)
$progressWriter = [IO.StreamWriter]::new([Console]::OpenStandardOutput(), $consoleEncoding, 1024, $true)
$progressWriter.AutoFlush = $true
function Write-UninstallStage([string]$Text) {
    $script:stage = $Text
    $progressWriter.WriteLine("FILEEXPORT_PROGRESS: $Text")
}
function Remove-FileExportCertificate([Security.Cryptography.X509Certificates.X509Certificate2]$Certificate) {
    # 显式使用 Cert: 路径，确保从文件系统启动时能绑定证书提供程序的 DeleteKey 参数。
    $certPath = 'Cert:\LocalMachine\My\' + $Certificate.Thumbprint
    if ($Certificate.HasPrivateKey) { Remove-Item -LiteralPath $certPath -DeleteKey -Force }
    else { Remove-Item -LiteralPath $certPath -Force }
    if (Test-Path -LiteralPath $certPath) { throw "无法清除 FileExport 证书 $($Certificate.Thumbprint)。" }
}
$AppDir = [IO.Path]::GetFullPath($AppDir).TrimEnd('\')
$root = Join-Path $env:ProgramData 'FileExportVM'
$pgHome = Join-Path $env:ProgramFiles 'FileExportVM-PostgreSQL'
$diagnostics = Join-Path $env:ProgramData 'FileExportDiagnostics'
$usbKey = 'HKLM:\SOFTWARE\FileExport\UsbPolicy'
$deviceKey = 'HKLM:\SOFTWARE\FileExport\ProvisionedDevices'
$privateGuid = '{6F4E4C50-1A60-4C67-A5EB-40FE2143CB40}'
$sc = Join-Path ([Environment]::SystemDirectory) 'sc.exe'
$pnp = Join-Path ([Environment]::SystemDirectory) 'pnputil.exe'
$restart = $false

function Remove-StationCertificates {
    $owned = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $certKey = 'HKLM:\SOFTWARE\FileExport\StationCertificates'
    if (Test-Path -LiteralPath $certKey) {
        foreach ($thumb in (Get-Item -LiteralPath $certKey).GetValueNames()) { [void]$owned.Add($thumb) }
    }
    foreach ($settings in @((Join-Path $AppDir 'station\appsettings.json'),(Join-Path $root 'retained-station.json'))) {
        if (Test-Path -LiteralPath $settings -PathType Leaf) {
            $thumb = (Get-Content -Raw -LiteralPath $settings -Encoding UTF8 | ConvertFrom-Json).CertificateThumbprint
            if ($thumb -notmatch '^[0-9A-F]{40}$') { throw '客户端配置中的证书指纹无效。' }
            [void]$owned.Add($thumb)
        }
    }
    # 早期安装未保存指纹列表。仅认领显式授予本机输出服务访问权限的自签名证书。
    $sid = $null
    if (Get-Service -Name FileExportStation -ErrorAction SilentlyContinue) {
        $sid = [Security.Principal.NTAccount]::new('NT SERVICE\FileExportStation').Translate([Security.Principal.SecurityIdentifier])
    }
    foreach ($cert in @(Get-ChildItem Cert:\LocalMachine\My | Where-Object {
        $_.Subject -like 'CN=FileExport Output *' -and $_.Issuer -eq $_.Subject
    })) {
        if (!$owned.Contains($cert.Thumbprint) -and $sid -and $cert.HasPrivateKey) {
            $rsa = $null
            try {
                $rsa = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
                if ($rsa -is [Security.Cryptography.RSACng] -and $rsa.Key.IsMachineKey) {
                    $options = [Enum]::ToObject([Security.Cryptography.CngPropertyOptions],4)
                    $bytes = $rsa.Key.GetProperty('Security Descr',$options).GetValue()
                    $acl = [Security.AccessControl.RawSecurityDescriptor]::new($bytes,0)
                    foreach ($ace in $acl.DiscretionaryAcl) {
                        if (!$ace.IsInherited -and $ace.AceType -eq 'AccessAllowed' -and $ace.SecurityIdentifier -eq $sid) {
                            [void]$owned.Add($cert.Thumbprint)
                        }
                    }
                }
            } catch [Security.Cryptography.CryptographicException] {
                Write-UninstallStage '无法核实历史证书归属，已保留该证书。'
            } finally { if ($rsa) { $rsa.Dispose() } }
        }
        if ($owned.Contains($cert.Thumbprint)) { Remove-FileExportCertificate $cert }
    }
    foreach ($thumb in $owned) {
        if ($thumb -match '^[0-9A-F]{40}$' -and (Test-Path -LiteralPath ('Cert:\LocalMachine\My\' + $thumb))) {
            throw "未能清除登记的终端证书 $thumb。"
        }
    }
}

# Never recurse through a junction/symlink, or delete the entire arbitrary
# installation parent. All callers below name FileExport-owned locations.
function Assert-NoRedirectedParent([string]$Path) {
    $parent = Split-Path -Parent ([IO.Path]::GetFullPath($Path))
    while ($parent) {
        if (Test-Path -LiteralPath $parent) {
            $entry = Get-Item -LiteralPath $parent -Force
            if (!$entry.PSIsContainer -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw "目录的上级路径存在重解析点或不是目录，无法安全清理：$parent"
            }
        }
        $next = Split-Path -Parent $parent
        if (!$next -or $next -eq $parent) { break }
        $parent = $next
    }
}
function Remove-ProductPath([string]$Path) {
    Assert-NoRedirectedParent $Path
    if (!(Test-Path -LiteralPath $Path)) { return }
    Remove-ProductEntry (Get-Item -LiteralPath $Path -Force)
}

function Remove-ProductEntry([IO.FileSystemInfo]$Item) {
    # 只遍历已验证根目录下的普通目录，链接只删除链接自身。
    $directory = $Item -is [IO.DirectoryInfo]
    $link = $Item.Attributes -band [IO.FileAttributes]::ReparsePoint
    if ($directory -and !$link) {
        foreach ($child in $Item.GetFileSystemInfos()) { Remove-ProductEntry $child }
    }
    $wait = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        try {
            if (!$link -and ($Item.Attributes -band [IO.FileAttributes]::ReadOnly)) {
                $Item.Attributes = $Item.Attributes -band (-bnot [IO.FileAttributes]::ReadOnly)
            }
            $Item.Delete()
            return
        } catch {
            $cause = $_.Exception.GetBaseException()
            $code = $cause.HResult -band 65535
            if ($code -in 2,3) { return }
            if ($code -notin 32,33) { throw }
            if ($wait.Elapsed.TotalSeconds -ge 15) {
                throw "文件持续被占用：$($Item.FullName)。请关闭占用程序后重试卸载。"
            }
            Write-UninstallStage "等待文件释放：$($Item.Name)（$([int]$wait.Elapsed.TotalSeconds) 秒）"
            Start-Sleep -Milliseconds 500
        }
    }
}
function Remove-FileExportDevice([string]$Id) {
    $path = "HKLM:\SYSTEM\CurrentControlSet\Enum\$Id"
    if (!(Test-Path -LiteralPath $path)) { return }
    Write-UninstallStage "正在注销专用盘设备 $Id…"
    $output = & $pnp /remove-device $Id
    $code = $LASTEXITCODE
    if ($code -eq 3010) { $script:restart = $true }
    elseif ($code -ne 0 -and (Test-Path -LiteralPath $path)) {
        throw "设备 $Id 注销失败，PnPUtil 退出码 $code。$($output -join ' ')"
    }
}

function Remove-BlockedDiskRecords([string]$PolicyKey,[string]$DenyList) {
    # 禁装失败的子节点可能归在“其他设备”下，不能按 DiskDrive 类过滤。
    $entriesPath = Join-Path $PolicyKey 'Entries'
    $devicesPath = Join-Path $PolicyKey 'Devices'
    if (!(Test-Path -LiteralPath $entriesPath) -or !(Test-Path -LiteralPath $devicesPath)) { return }
    $owned = Get-Item -LiteralPath $entriesPath
    $devices = Get-Item -LiteralPath $devicesPath
    $targets = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($name in $owned.GetValueNames()) {
        if ($name -match '^\d+$') { [void]$targets.Add([string]$owned.GetValue($name)) }
    }
    # 其他管理工具仍在限制的实例保留原状。
    if (Test-Path -LiteralPath $DenyList) {
        $remaining = Get-Item -LiteralPath $DenyList
        foreach ($name in $remaining.GetValueNames()) { [void]$targets.Remove([string]$remaining.GetValue($name)) }
    }
    foreach ($parent in $devices.GetValueNames()) {
        if ($parent -notmatch '^USB\\VID_[0-9A-F]{4}&PID_[0-9A-F]{4}\\([0-9A-Z_-]{1,100})$') { continue }
        $serial = $Matches[1]
        $id = [string]$devices.GetValue($parent)
        if (!$targets.Contains($id) -or $id -notmatch ('^USBSTOR\\DISK&[^\\*?/]+\\' + [regex]::Escape($serial) + '&0$')) { continue }
        if (!(Test-Path -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Enum\$id")) { continue }
        $node = Get-PnpDevice -InstanceId $id -ErrorAction Stop
        if ($node.Present -eq $false -or $node.ConfigManagerErrorCode -eq 28) {
            Remove-FileExportDevice $id
        }
    }
}

function Assert-OwnedService([string]$Name,[string]$Exe) {
    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if (!$service) { return }
    try {
        $image = [Environment]::ExpandEnvironmentVariables([string](Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$Name" -Name ImagePath).ImagePath)
        if ($image -notmatch ('^\s*(?:"' + [regex]::Escape($Exe) + '"|' + [regex]::Escape($Exe) + ')(?:\s|$)')) {
            throw "服务 $Name 不属于本安装目录，未执行卸载。"
        }
    } finally { $service.Dispose() }
}
function Stop-OwnedService([string]$Name,[string]$Exe) {
    Assert-OwnedService $Name $Exe
    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if (!$service) { return }
    try {
        if ($service.Status -ne 'Stopped') {
            Stop-Service -Name $Name -ErrorAction Stop
            $service.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(30))
        }
    } finally { $service.Dispose() }
}
function Delete-OwnedService([string]$Name,[string]$Exe) {
    Assert-OwnedService $Name $Exe
    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if (!$service) { return }
    $service.Dispose()
    & $sc delete $Name | Out-Null
    if ($LASTEXITCODE -notin @(0,1060,1072)) { throw "无法注销 $Name，错误码 $LASTEXITCODE。" }
    for ($i=0;$i -lt 20;$i++) {
        $s=Get-Service -Name $Name -ErrorAction SilentlyContinue
        if (!$s) { return }
        $s.Dispose()
        Start-Sleep -Milliseconds 250
    }
    throw "服务 $Name 尚未注销，请重启 Windows 后再次卸载。"
}

function Complete-ProductRemoval {
    Write-UninstallStage '正在清理用户日志和安装记录…'
    # All user profiles, including users other than the uninstalling administrator.
    $profiles=@(Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList' | ForEach-Object {
        $profilePath=(Get-ItemProperty -LiteralPath $_.PSPath).ProfileImagePath
        if ($profilePath) { [Environment]::ExpandEnvironmentVariables([string]$profilePath) }
    } | Where-Object {$_})
    $profiles+=@($env:USERPROFILE)
    foreach ($profile in $profiles | Sort-Object -Unique) {
        if (!(Test-Path -LiteralPath $profile -PathType Container)) { continue }
        foreach ($relative in @('AppData\Local\FileExport','AppData\Roaming\FileExport','AppData\Roaming\FileExport-Uninstall.log')) {
            Remove-ProductPath (Join-Path $profile $relative)
        }
    }
    # Remove installer-generated temporary logs recorded by Setup; do not
    # delete unrelated Windows installer logs or arbitrary /LOG destinations.
    $logKey='HKLM:\SOFTWARE\FileExport\SetupLogs'
    if (Test-Path -LiteralPath $logKey) {
        foreach ($log in (Get-Item -LiteralPath $logKey).GetValueNames()) {
            Assert-NoRedirectedParent $log
            if ((Split-Path -Leaf $log) -match '^Setup Log \d{4}-\d{2}-\d{2} #\d+\.txt$' -and
                (Test-Path -LiteralPath $log -PathType Leaf) -and
                (Select-String -LiteralPath $log -Pattern 'FileExport-(Setup|Office|Output|Server|Client)-x64-|71803F8E-48B3-48C4-AC3A-4591BD162050' -Quiet)) {
                Remove-ProductPath $log
            }
        }
    }
    Write-UninstallStage '正在清理应用程序文件…'
    $components = @('upgrade-history','release.json','部署与设备接入.md')
    if ($Edition -ne 'Server') { $components += 'desktop' }
    if ($serverInstall) { $components += 'server','FileExport-Root.cer' }
    if ($stationInstall) { $components += 'station' }
    foreach ($relative in $components) {
        Remove-ProductPath (Join-Path $AppDir $relative)
    }
    # tools 是本产品专用目录。清理升级及运行时生成的文件，保留卸载器负责删除的脚本。
    $tools = Join-Path $AppDir 'tools'
    if (Test-Path -LiteralPath $tools -PathType Container) {
        foreach ($entry in Get-ChildItem -LiteralPath $tools -Force) {
            if ($entry.Name -notin @('Uninstall-FileExport.ps1','Update-FileExport.ps1')) {
                Remove-ProductPath $entry.FullName
            }
        }
    }
    # Keep the uninstaller and helper available until Inno finishes its own file removal.
    $keys = @('HKLM:\SOFTWARE\FileExport','HKLM:\SOFTWARE\WOW6432Node\FileExport','HKLM:\SOFTWARE\FileExportRepair')
    foreach ($key in $keys) {
        if (Test-Path -LiteralPath $key) { Remove-Item -LiteralPath $key -Recurse -Force }
    }
    Write-UninstallStage '正在核对目录和服务清理结果…'
    $paths = @($diagnostics) + $keys
    foreach ($relative in $components) { $paths += Join-Path $AppDir $relative }
    if ($serverInstall) { $paths += $root,$pgHome }
    if ($stationInstall) { $paths += (Join-Path $root 'station'),(Join-Path $root 'retained-station.json') }
    foreach ($path in $paths) {
        if (Test-Path -LiteralPath $path) { throw "卸载后仍存在：$path" }
    }
    foreach ($name in $servicePaths.Keys) {
        if (Get-Service -Name $name -ErrorAction SilentlyContinue) { throw "卸载后仍存在服务：$name" }
    }
}

try {
    Write-UninstallStage '正在核对安装目录和服务…'
    # Require the registered installation; do not accept an arbitrary target directory.
    $installKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{71803F8E-48B3-48C4-AC3A-4591BD162050}_is1'
    $installed = Get-ItemProperty -LiteralPath $installKey
    $registeredPath = if ($installed.'Inno Setup: App Path') { [string]$installed.'Inno Setup: App Path' } else { [string]$installed.InstallLocation }
    if (!$registeredPath -or [IO.Path]::GetFullPath($registeredPath).TrimEnd('\') -ine $AppDir -or
        $AppDir -ieq [IO.Path]::GetPathRoot($AppDir).TrimEnd('\')) {
        throw '卸载目录与本机安装记录不一致，未执行卸载。'
    }
    foreach ($path in @($AppDir,$root,$pgHome,$diagnostics,(Join-Path $AppDir 'tools'))) {
        Assert-NoRedirectedParent $path
        if ((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "专属目录被重定向，未执行卸载：$path"
        }
    }
    # Cert: is registered by the Security module, which is not always auto-loaded
    # in a fresh noninteractive Windows PowerShell process.
    $securityManifest = Join-Path $PSHOME 'Modules\Microsoft.PowerShell.Security\Microsoft.PowerShell.Security.psd1'
    Import-Module -Name $securityManifest -ErrorAction Stop
    if (!(Get-PSDrive -Name Cert -ErrorAction SilentlyContinue)) {
        New-PSDrive -Name Cert -PSProvider Certificate -Root '\' -Scope Script | Out-Null
    }
    $serverExe=Join-Path $AppDir 'server\Server.exe'
    $stationExe=Join-Path $AppDir 'station\StationService.exe'
    # 只在本安装包含服务端或输出端时要求整套业务数据。办公端保留配置不依赖本机数据库。
    $serverInstall = $Edition -eq 'Server' -or ($Edition -eq 'VM' -and (Test-Path -LiteralPath $serverExe))
    $stationInstall = $Edition -eq 'Client' -or ($Edition -eq 'VM' -and (Test-Path -LiteralPath $stationExe))
    if ($KeepData -and $stationInstall -and !(Test-Path -LiteralPath (Join-Path $AppDir 'station\appsettings.json') -PathType Leaf) -and
        !(Test-Path -LiteralPath (Join-Path $root 'retained-station.json') -PathType Leaf)) {
        throw '未找到可保留的终端配置，未开始卸载。'
    }
    if ($KeepData -and $serverInstall) {
        foreach ($required in @(
            (Join-Path $root 'api.json'),
            (Join-Path $root 'scan.json'),
            (Join-Path $root 'migration.dpapi'),
            (Join-Path $root 'postgres\PG_VERSION'),
            (Join-Path $pgHome 'bin\pg_ctl.exe'),
            $(if ($Edition -ne 'Server') { Join-Path $AppDir 'station\appsettings.json' })
        )) {
            if ($required -and !(Test-Path -LiteralPath $required -PathType Leaf)) {
                throw "保留的数据不完整，未继续卸载：$required。请改用彻底删除。"
            }
        }
    }
    $servicePaths=[ordered]@{
        FileExportStation=$stationExe
        FileExportUsbProvisioner=$stationExe
        FileExportScan=$serverExe
        FileExportApi=$serverExe
        'FileExportVM-PostgreSQL'=(Join-Path $pgHome 'bin\pg_ctl.exe')
    }
    if (!$stationInstall) {
        $servicePaths.Remove('FileExportStation')
        $servicePaths.Remove('FileExportUsbProvisioner')
    }
    if ($serverInstall) {
        Get-NetFirewallRule -Name FileExportHttps,FileExportHttpsLocal -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    } else {
        $servicePaths.Remove('FileExportApi')
        $servicePaths.Remove('FileExportScan')
        $servicePaths.Remove('FileExportVM-PostgreSQL')
    }
    # Check all service paths before stopping processes or changing machine state.
    foreach ($name in $servicePaths.Keys) { Assert-OwnedService $name $servicePaths[$name] }
    Write-UninstallStage '正在关闭客户端…'
    # Stop only executables belonging to this installation, including other login sessions.
    $desktop = Join-Path $AppDir 'desktop\DesktopClient.exe'
    foreach ($process in Get-Process -Name DesktopClient -ErrorAction SilentlyContinue) {
        try {
            $image = $null
            $readable = $true
            try { $image = $process.Path } catch { $readable = $false }
            if ($readable -and $image -ieq $desktop) {
                $process.CloseMainWindow() | Out-Null
                if (!$process.WaitForExit(3000)) { $process.Kill(); $process.WaitForExit(10000) | Out-Null }
                if (!$process.HasExited) { throw '无法关闭文件外发客户端。' }
            }
        } finally { $process.Dispose() }
    }
    if (!$KeepData -and $DeactivateStation -and $stationInstall -and !$serverInstall -and
        (Test-Path -LiteralPath $stationExe) -and (Test-Path -LiteralPath (Join-Path $AppDir 'station\appsettings.json'))) {
        Write-UninstallStage '正在通知服务端停用本机终端…'
        & $stationExe --deactivate | Out-Null
        if ($LASTEXITCODE -eq 409) { throw '终端有未完成的介质或交付任务，请先核对或选择保留数据卸载。' }
        if ($LASTEXITCODE) {
            $progressWriter.WriteLine("FILEEXPORT_NOTICE: 未能确认服务端停用本机，代码 $LASTEXITCODE。请在服务管理中核对终端状态。")
        }
    }
    foreach ($name in $servicePaths.Keys) {
        Write-UninstallStage "正在停止服务 $name…"
        Stop-OwnedService $name $servicePaths[$name]
    }
    Write-UninstallStage '正在撤销专用盘安装限制…'
    # 只撤销本产品写入且仍然匹配的实例。保留其他软件的设备安装限制。
    $policyKey = 'HKLM:\SOFTWARE\FileExport\DiskPolicy'
    if ($stationInstall -and (Test-Path -LiteralPath $policyKey)) {
        $restrictions = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\DeviceInstall\Restrictions'
        $denyList = Join-Path $restrictions 'DenyInstanceIDs'
        $entries = Join-Path $policyKey 'Entries'
        if ((Test-Path -LiteralPath $entries) -and (Test-Path -LiteralPath $denyList)) {
            $ours = Get-Item -LiteralPath $entries
            $list = Get-Item -LiteralPath $denyList
            foreach ($name in $ours.GetValueNames()) {
                if ($name -match '^\d+$' -and $list.GetValue($name) -eq $ours.GetValue($name)) {
                    Remove-ItemProperty -LiteralPath $denyList -Name $name
                }
            }
        }
        if ((Test-Path -LiteralPath $restrictions) -and
            (!(Test-Path -LiteralPath $denyList) -or !(Get-Item -LiteralPath $denyList).ValueCount)) {
            foreach ($flag in 'DenyInstanceIDs','DenyInstanceIDsRetroactive') {
                if ((Get-Item -LiteralPath $policyKey).GetValue($flag) -eq 1 -and
                    (Get-Item -LiteralPath $restrictions).GetValue($flag) -eq 1) {
                    Remove-ItemProperty -LiteralPath $restrictions -Name $flag
                }
            }
        }
        # 撤销限制后再删除安装失败的子设备记录，下一次插入时由 Windows 重新枚举。
        Write-UninstallStage '正在清理专用盘的旧磁盘设备记录…'
        Remove-BlockedDiskRecords $policyKey $denyList
    }

    # 只核对本产品记录的实例，不遍历 Windows 其他设备的受保护注册表项。
    if ($stationInstall) {
        Write-UninstallStage '正在核对专用盘设备记录…'
        $ids = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($record in 'ProvisionedDevices','RegisteredDevices') {
            $key = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey("SOFTWARE\FileExport\$record")
            if (!$key) { continue }
            try {
                foreach ($id in $key.GetValueNames()) {
                    if ($id -notmatch '^USB\\VID_[0-9A-F]{4}&PID_[0-9A-F]{4}\\[0-9A-Z_-]{1,100}$') { continue }
                    if ($key.GetValue($id) -ne 1) { continue }
                    $path = "SYSTEM\CurrentControlSet\Enum\$id"
                    $device = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($path)
                    if (!$device) { continue }
                    try {
                        # 普通 USBSTOR 设备可能仅登记过，不得卸载。
                        if ($device.GetValue('Service') -ne 'WinUSB') { continue }
                        if ($record -eq 'RegisteredDevices') {
                            $params = $device.OpenSubKey('Device Parameters')
                            if (!$params) { continue }
                            try {
                                if (@($params.GetValue('DeviceInterfaceGUIDs')) -notcontains $privateGuid) { continue }
                            } finally { $params.Dispose() }
                        }
                        [void]$ids.Add($id)
                    } finally { $device.Dispose() }
                }
            } finally { $key.Dispose() }
        }
        foreach ($id in $ids) { Remove-FileExportDevice $id }
        # 子、父节点处理完成后才清理映射，中断重试时仍可定位原设备。
        if (Test-Path -LiteralPath $policyKey) { Remove-Item -LiteralPath $policyKey -Recurse -Force }
        Write-UninstallStage '正在恢复 USB 存储服务设置…'
        # Restore the saved startup values, not arbitrary defaults. Respect a
        # value already changed away from our disabled setting by another tool.
        if (Test-Path -LiteralPath $usbKey) {
            $saved=Get-ItemProperty -LiteralPath $usbKey
            foreach ($driver in @('USBSTOR','UASPStor')) {
                $value=$saved.$driver
                if ($null -eq $value -or $value -notin @(0,1,2,3,4)) { throw "缺少 $driver 原始配置，无法自动恢复。" }
                $key="HKLM:\SYSTEM\CurrentControlSet\Services\$driver"
                if ((Get-ItemProperty -LiteralPath $key -Name Start).Start -eq 4) {
                    Set-ItemProperty -LiteralPath $key -Name Start -Value ([int]$value)
                    if ((Get-ItemProperty -LiteralPath $key -Name Start).Start -ne [int]$value) { throw "恢复 $driver 失败。" }
                }
            }
            $restart=$true
        }
        if ($ids.Count) { $restart=$true }
    }

    if ($KeepData) {
        Write-UninstallStage '正在保留业务数据及配置…'
        # Retain the dedicated database engine and its data together for reinstall.
        $settings=Join-Path $AppDir 'station\appsettings.json'
        if ($stationInstall -and (Test-Path -LiteralPath $settings -PathType Leaf)) {
            Copy-Item -LiteralPath $settings -Destination (Join-Path $root 'retained-station.json') -Force
        }
        foreach ($name in $servicePaths.Keys) { Delete-OwnedService $name $servicePaths[$name] }
        Write-UninstallStage '正在删除程序文件，保留业务数据…'
        $remove = @($diagnostics,(Join-Path $AppDir 'upgrade-history'))
        if ($Edition -ne 'Server') { $remove += Join-Path $AppDir 'desktop' }
        if ($serverInstall) { $remove += (Join-Path $AppDir 'server'),(Join-Path $AppDir 'FileExport-Root.cer') }
        if ($stationInstall) { $remove += Join-Path $AppDir 'station' }
        foreach ($path in $remove) { Remove-ProductPath $path }
        if ($stationInstall) {
            foreach ($key in @($deviceKey,$usbKey,'HKLM:\SOFTWARE\FileExport\RegisteredDevices')) {
                if (Test-Path -LiteralPath $key) { Remove-Item -LiteralPath $key -Recurse -Force }
            }
        }
        foreach ($name in $servicePaths.Keys) {
            $left=Get-Service -Name $name -ErrorAction SilentlyContinue
            if ($left) { $left.Dispose(); throw "卸载后仍存在服务：$name" }
        }
        if ($stationInstall -and !(Test-Path -LiteralPath (Join-Path $root 'retained-station.json') -PathType Leaf)) {
            throw '未找到保留的终端配置。'
        }
        if ($serverInstall) {
            foreach ($required in @(
                (Join-Path $root 'api.json'),
                (Join-Path $root 'scan.json'),
                (Join-Path $root 'migration.dpapi'),
                $(if ($Edition -ne 'Server') { Join-Path $root 'retained-station.json' }),
                (Join-Path $root 'postgres\PG_VERSION'),
                (Join-Path $pgHome 'bin\pg_ctl.exe')
            )) {
                if ($required -and !(Test-Path -LiteralPath $required -PathType Leaf)) { throw "保留数据时丢失：$required" }
            }
        }
        if ($restart) { exit 3010 }
        exit 0
    }

    if (!$serverInstall) {
        if ($stationInstall) {
            Write-UninstallStage '正在清理客户端证书及私钥…'
            Remove-StationCertificates
            Write-UninstallStage '正在注销客户端服务…'
            foreach ($name in $servicePaths.Keys) { Delete-OwnedService $name $servicePaths[$name] }
            Write-UninstallStage '正在清理客户端数据及修复备份…'
            foreach ($relative in 'station','retained-station.json') { Remove-ProductPath (Join-Path $root $relative) }
            if (Test-Path -LiteralPath $root) {
                foreach ($backup in Get-ChildItem -LiteralPath $root -Directory -Force) {
                    if ($backup.Name -match '^station-backup-\d{8}-\d{6}$') { Remove-ProductPath $backup.FullName }
                }
                if (!(Get-ChildItem -LiteralPath $root -Force)) { [IO.Directory]::Delete($root) }
            }
        }
        Remove-ProductPath $diagnostics
        Complete-ProductRemoval
        if ($restart) { exit 3010 }
        exit 0
    }
    # Remove the isolated EDB installation using its own uninstaller first.
    $pgUninstaller=Join-Path $pgHome 'uninstall-postgresql.exe'
    if (Test-Path -LiteralPath $pgUninstaller -PathType Leaf) {
        Assert-NoRedirectedParent $pgUninstaller
        if ((Get-Item -LiteralPath $pgUninstaller -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw '专用 PostgreSQL 卸载程序被重定向。' }
        Write-UninstallStage '正在卸载专用 PostgreSQL，等待数据库卸载程序退出…'
        # 等待 EDB 启动器及其子进程全部退出，再处理残留目录。
        $process = Start-Process -FilePath $pgUninstaller -ArgumentList @('--mode','unattended','--unattendedmodeui','none') -Wait -PassThru -WindowStyle Hidden
        try {
            if ($process.ExitCode -eq 3010) { $restart=$true }
            elseif ($process.ExitCode -ne 0) { throw "专用 PostgreSQL 卸载失败，退出码 $($process.ExitCode)。" }
        } finally { $process.Dispose() }
    }
    foreach ($name in $servicePaths.Keys) { Delete-OwnedService $name $servicePaths[$name] }

    Write-UninstallStage '正在清理专用数据库程序目录…'
    Remove-ProductPath $pgHome
    Write-UninstallStage '正在清理证书和注册信息…'
    # Only the installation's private CA and certificates issued by that CA.
    # Never delete arbitrary localhost certificates or shared trusted roots.
    $caName='CN=FileExport VM Local CA'
    foreach ($cert in @(Get-ChildItem Cert:\LocalMachine\My | Where-Object {
        $_.Subject -eq $caName -or ($_.Issuer -eq $caName -and $_.Subject -in @('CN=localhost','CN=FileExport VM Station'))
    })) {
        Remove-FileExportCertificate $cert
    }
    foreach ($cert in @(Get-ChildItem Cert:\LocalMachine\Root | Where-Object {$_.Subject -eq $caName -and $_.Issuer -eq $caName})) {
        $certPath='Cert:\LocalMachine\Root\'+$cert.Thumbprint
        Remove-Item -LiteralPath $certPath -Force
        if (Test-Path -LiteralPath $certPath) { throw "无法清除 FileExport 根证书 $($cert.Thumbprint)。" }
    }
    foreach ($source in @('FileExport-Api','FileExport-Scan')) {
        if ([Diagnostics.EventLog]::SourceExists($source)) { Remove-EventLog -Source $source }
    }

    # EDB normally removes these registrations itself. Remove only records
    # whose location or service explicitly names our dedicated instance.
    foreach ($parent in @('HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall',
        'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall',
        'HKLM:\SOFTWARE\PostgreSQL\Installations','HKLM:\SOFTWARE\PostgreSQL\Services',
        'HKLM:\SOFTWARE\WOW6432Node\PostgreSQL\Installations','HKLM:\SOFTWARE\WOW6432Node\PostgreSQL\Services')) {
        if (!(Test-Path -LiteralPath $parent)) { continue }
        foreach ($entry in Get-ChildItem -LiteralPath $parent) {
            $v=Get-ItemProperty -LiteralPath $entry.PSPath
            $location=@($v.InstallLocation,$v.'Base Directory',$v.'Installation Directory') | Where-Object {$_ -and ([string]$_).TrimEnd('\') -ieq $pgHome}
            $command=[string]$v.UninstallString
            $ownCommand=$command -match ('^"?' + [regex]::Escape($pgHome+'\') )
            if ($location -or $ownCommand -or $v.'Service ID' -eq 'FileExportVM-PostgreSQL' -or $entry.PSChildName -eq 'FileExportVM-PostgreSQL') {
                Remove-Item -LiteralPath $entry.PSPath -Recurse -Force
            }
        }
    }

    Write-UninstallStage '正在清理业务数据与文件库…'
    Remove-ProductPath $root
    Remove-ProductPath $diagnostics
    # Old reinstall script produced these exact timestamped backup names.
    foreach ($base in @($root,$pgHome,$AppDir)) {
        $parent=Split-Path -Parent $base
        if (!(Test-Path -LiteralPath $parent -PathType Container)) { continue }
        $pattern='^'+[regex]::Escape((Split-Path -Leaf $base))+'\.backup-\d{8}-\d{6}-[0-9a-f]{8}$'
        foreach ($backup in Get-ChildItem -LiteralPath $parent -Directory -Force | Where-Object {$_.Name -match $pattern}) {
            Remove-ProductPath $backup.FullName
        }
    }
    Complete-ProductRemoval
    if ($restart) { exit 3010 }
    exit 0
} catch {
    $detail = '{0} 第 {1} 行，{2}：{3}' -f $stage,$_.InvocationInfo.ScriptLineNumber,$_.FullyQualifiedErrorId,$_.Exception.GetBaseException().Message
    $progressWriter.WriteLine('FILEEXPORT_UNINSTALL_FAILED: '+($detail -replace '[\r\n]+',' '))
    exit 1
}
