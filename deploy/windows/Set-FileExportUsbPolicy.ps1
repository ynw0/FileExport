[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
# 仅由专用输出端安装流程调用；不在办公客户端配置。
$disks = @(Get-Disk -ErrorAction Stop)
if (!$disks.Count -or @($disks | Where-Object { ($_.IsBoot -or $_.IsSystem) -and $_.BusType -eq 'USB' }).Count) {
    throw '无法确认系统磁盘不依赖 USB 存储，停止配置。'
}
$key = 'HKLM:\SOFTWARE\FileExport\UsbPolicy'
$services = @('USBSTOR', 'UASPStor')
$original = @{}
foreach ($service in $services) {
    $path = "HKLM:\SYSTEM\CurrentControlSet\Services\$service"
    $original[$service] = (Get-ItemProperty -LiteralPath $path -Name Start).Start
}
if (!(Test-Path -LiteralPath $key)) {
    New-Item -Path $key -Force | Out-Null
    foreach ($service in $services) {
        New-ItemProperty -LiteralPath $key -Name $service -Value $original[$service] -PropertyType DWord | Out-Null
    }
}
foreach ($service in $services) {
    Set-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$service" -Name Start -Value 4
}
foreach ($service in $services) {
    if ((Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$service" -Name Start).Start -ne 4) {
        throw "无法确认 $service 已禁用，停止输出机配置。"
    }
}
# 不临时开放普通存储。已有普通磁盘接口必须在重启后消失，运行时也会复核。
