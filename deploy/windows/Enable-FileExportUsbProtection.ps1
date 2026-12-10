[CmdletBinding()]
param([string] $DeviceInstanceId, [switch] $Apply)
$ErrorActionPreference = 'Stop'
$encoding = [Text.UTF8Encoding]::new($false)
$log = [IO.StreamWriter]::new([Console]::OpenStandardOutput(),$encoding,1024,$true)
$log.AutoFlush = $true
[Console]::SetOut($log)
trap {
    [Console]::WriteLine('USB_SETUP_FAILED: ' + $_.Exception.GetBaseException().Message)
    exit 1
}

if (!$Apply) { throw '请确认此机是专用输出机，再应用介质管控。' }
$actor = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    $principal = [Security.Principal.WindowsPrincipal]::new($actor)
    if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw '请以管理员身份运行输出机介质配置。'
    }
}
finally { $actor.Dispose() }
$null = Get-Service -Name FileExportStation
$account = [Security.Principal.NTAccount]::new('NT SERVICE\FileExportStation')
$sid = $account.Translate([Security.Principal.SecurityIdentifier]).Value
$candidates = @(
    foreach ($item in Get-PnpDevice -Class USBDevice -PresentOnly) {
        if ($item.InstanceId -notmatch '^USB\\VID_[0-9A-F]{4}&PID_[0-9A-F]{4}\\[A-Z0-9_-]{1,100}$') { continue }
        $deviceService = Get-PnpDeviceProperty -InstanceId $item.InstanceId -KeyName 'DEVPKEY_Device_Service' -ErrorAction SilentlyContinue
        $inf = Get-PnpDeviceProperty -InstanceId $item.InstanceId -KeyName 'DEVPKEY_Device_DriverInfPath' -ErrorAction SilentlyContinue
        $compatible = Get-PnpDeviceProperty -InstanceId $item.InstanceId -KeyName 'DEVPKEY_Device_CompatibleIds' -ErrorAction SilentlyContinue
        if ($deviceService.Data -ieq 'WinUSB' -and $inf.Data -ieq 'winusb.inf' -and
            $compatible.Data -contains 'USB\Class_08&SubClass_06&Prot_50' -and $item.Status -eq 'OK') { $item }
    }
)
if ($DeviceInstanceId) {
    $candidates = @($candidates | Where-Object InstanceId -IEQ $DeviceInstanceId)
}
if ($candidates.Count -eq 0) { throw '请先在设备管理器把空白专用盘切换到微软 WinUSB。当前没有找到符合条件的 U 盘。' }
if ($candidates.Count -gt 1) { throw '连接了多只候选盘。请保留这次要配置的一只，再运行工具。' }
$device = $candidates[0]

# 先保存所选 WinUSB 设备的私有接口和 ACL，再关闭普通存储驱动。
foreach ($service in @('USBSTOR','UASPStor')) {
    $null = Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$service" -Name Start
}
Add-Type -Path (Join-Path $PSScriptRoot 'PrivateUsbDeviceProvisioning.cs')
[FileExport.Deployment.PrivateUsbDeviceProvisioning]::Configure($device.InstanceId, $sid)
foreach ($service in @('USBSTOR','UASPStor')) {
    Set-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$service" -Name Start -Value 4
}
[Console]::WriteLine("USB_SETUP_COMPLETE: $($device.InstanceId)")
