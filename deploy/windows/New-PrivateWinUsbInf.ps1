#requires -Version 7
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidatePattern('^[0-9a-fA-F]{4}$')] [string] $VendorId,
    [Parameter(Mandatory)] [ValidatePattern('^[0-9a-fA-F]{4}$')] [string] $ProductId,
    [Parameter(Mandatory)] [datetime] $DriverDate,
    [Parameter(Mandatory)] [version] $DriverVersion,
    [Parameter(Mandatory)] [string] $OutputDirectory
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw '设备安装描述必须在 Windows 上生成。' }
if ($DriverVersion.Build -lt 0 -or $DriverVersion.Revision -lt 0) { throw '驱动版本需要四段数字。' }
$account = [System.Security.Principal.NTAccount]::new('NT SERVICE\FileExportStation')
$sid = $account.Translate([System.Security.Principal.SecurityIdentifier]).Value
$vid = $VendorId.ToUpperInvariant()
$pid = $ProductId.ToUpperInvariant()
$date = $DriverDate.ToString('MM/dd/yyyy', [cultureinfo]::InvariantCulture)
$folder = Get-Item -LiteralPath $OutputDirectory
if (!$folder.PSIsContainer) { throw '输出路径须为已存在的目录。' }
$path = Join-Path $folder.FullName 'FileExportPrivateUsb.inf'

# 仅生成为指定 VID/PID 安装微软 WinUSB 的 INF。目录签名由发布流程提供。
$source = @'
[Version]
Signature="$Windows NT$"
Class=USBDevice
ClassGuid={88BAE032-5A81-49F0-BC3D-A4FF138216D6}
Provider=%Provider%
CatalogFile=FileExportPrivateUsb.cat
PnpLockdown=1
DriverVer=@DATE@,@VERSION@

[Manufacturer]
%Provider%=Models,NTamd64

[Models.NTamd64]
%DeviceName%=PrivateUsb_Install,USB\VID_@VID@&PID_@PID@

[PrivateUsb_Install]
Include=winusb.inf
Needs=WINUSB.NT

[PrivateUsb_Install.Services]
Include=winusb.inf
Needs=WINUSB.NT.Services

[PrivateUsb_Install.HW]
AddReg=PrivateUsb_Settings

[PrivateUsb_Settings]
HKR,,DeviceInterfaceGUIDs,0x00010000,"{6F4E4C50-1A60-4C67-A5EB-40FE2143CB40}"
HKR,,Security,,"O:SYG:SYD:P(A;;GRGW;;;@SID@)"
HKR,,DeviceCharacteristics,0x00010001,0x00000100

[Strings]
Provider="FileExport"
DeviceName="FileExport Private Transfer Media"
'@
$source = $source.Replace('@DATE@', $date).Replace('@VERSION@', $DriverVersion.ToString())
$source = $source.Replace('@VID@', $vid).Replace('@PID@', $pid).Replace('@SID@', $sid)
$stream = [IO.File]::Open($path, [IO.FileMode]::CreateNew)
try {
    $bytes = [Text.Encoding]::ASCII.GetBytes($source)
    $stream.Write($bytes, 0, $bytes.Length)
}
finally { $stream.Dispose() }
Get-Item -LiteralPath $path
