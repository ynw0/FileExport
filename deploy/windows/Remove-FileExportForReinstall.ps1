[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $AppDir,
    [switch] $WithDatabase
)

$ErrorActionPreference = 'Stop'
$encoding = [Text.UTF8Encoding]::new($false)
$log = [IO.StreamWriter]::new([Console]::OpenStandardOutput(),$encoding,1024,$true)
$log.AutoFlush = $true
[Console]::SetOut($log)
trap {
    [Console]::WriteLine('UNINSTALL_FAILED: ' + $_.Exception.GetBaseException().Message)
    exit 1
}

$appKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{71803F8E-48B3-48C4-AC3A-4591BD162050}_is1'
$oldInstall = Get-ItemProperty -LiteralPath $appKey -ErrorAction SilentlyContinue
$oldApp = if ($oldInstall -and $oldInstall.'Inno Setup: App Path') { $oldInstall.'Inno Setup: App Path' } else { $AppDir }
$oldApp = [IO.Path]::GetFullPath($oldApp)
$pgHome = Join-Path $env:ProgramFiles 'FileExportVM-PostgreSQL'
$vmData = Join-Path $env:ProgramData 'FileExportVM'
$backupSuffix = '.backup-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0,8)

function Stop-InstalledService {
    param([string] $Name,[string] $Executable)
    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if (!$service) { return }
    $config = Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$Name" -Name ImagePath
    if ($config.ImagePath -notmatch ('^"?' + [regex]::Escape($Executable) + '(?:"|\s|$)')) {
        throw "服务 $Name 指向其他程序，安装器停止卸载。"
    }
    try {
        Stop-Service -Name $Name
        $service.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(30))
    }
    finally { $service.Dispose() }
}

function Unregister-StoppedService {
    param([string] $Name)
    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if (!$service) { return }
    $service.Dispose()
    & (Join-Path ([Environment]::SystemDirectory) 'sc.exe') delete $Name | Out-Null
    if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 1060 -and $LASTEXITCODE -ne 1072) {
        throw "无法注销服务 $Name，Windows 返回 $LASTEXITCODE。"
    }
}

function Save-OldFolder {
    param([string] $Path)
    if (!(Test-Path -LiteralPath $Path)) { return }
    $item = Get-Item -LiteralPath $Path -Force
    $expected = [IO.Path]::GetFullPath($Path)
    if (!$item.PSIsContainer -or $item.FullName -ine $expected -or
        ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "无法备份目录 $Path。"
    }
    $destination = Join-Path $item.Parent.FullName ($item.Name + $backupSuffix)
    Move-Item -LiteralPath $item.FullName -Destination $destination
    [Console]::WriteLine("BACKUP: $destination")
}

$server = Join-Path $oldApp 'server\Server.exe'
Stop-InstalledService 'FileExportStation' (Join-Path $oldApp 'station\StationService.exe')
Stop-InstalledService 'FileExportUsbProvisioner' (Join-Path $oldApp 'station\StationService.exe')
Stop-InstalledService 'FileExportScan' $server
Stop-InstalledService 'FileExportApi' $server
foreach ($service in @('FileExportStation','FileExportUsbProvisioner','FileExportScan','FileExportApi')) {
    Unregister-StoppedService $service
}

if ($WithDatabase) {
    Stop-InstalledService 'FileExportVM-PostgreSQL' (Join-Path $pgHome 'bin\pg_ctl.exe')
    Save-OldFolder $vmData
    $pgUninstaller = Join-Path $pgHome 'uninstall-postgresql.exe'
    if (Test-Path -LiteralPath $pgUninstaller -PathType Leaf) {
        $job = Start-Process -FilePath $pgUninstaller -ArgumentList '--mode','unattended' -Wait -PassThru -WindowStyle Hidden
        if ($job.ExitCode -ne 0) { throw "旧版专用 PostgreSQL 卸载失败，退出码 $($job.ExitCode)。" }
    }
    Unregister-StoppedService 'FileExportVM-PostgreSQL'
    if (Test-Path -LiteralPath $pgHome) { Save-OldFolder $pgHome }
}

if ($oldInstall) {
    $uninstallCommand = [string]$oldInstall.UninstallString
    $match = [regex]::Match($uninstallCommand, '^\s*(?:"([^"]+)"|([^\s]+))')
    $uninstall = if ($match.Groups[1].Success) { $match.Groups[1].Value } else { $match.Groups[2].Value }
    if (!$uninstall -or (Split-Path -Parent $uninstall) -ine $oldApp -or
        (Split-Path -Leaf $uninstall) -notmatch '^unins[0-9]+\.exe$') {
        throw '无法确定旧版文件外发的卸载程序。'
    }
    if (Test-Path -LiteralPath $uninstall -PathType Leaf) {
        $job = Start-Process -FilePath $uninstall -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/LOG' -Wait -PassThru -WindowStyle Hidden
        if ($job.ExitCode -ne 0) { throw "旧版文件外发卸载失败，退出码 $($job.ExitCode)。" }
    }
}
[Console]::WriteLine('Old FileExport installation cleared.')
