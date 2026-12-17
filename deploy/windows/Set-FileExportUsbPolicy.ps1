[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
# 通用 U 盘版本不禁用 USBSTOR 或 UASPStor。普通 U 盘继续由终端安全软件管理。
throw '通用 U 盘版本不禁用普通 USB 存储驱动。'
