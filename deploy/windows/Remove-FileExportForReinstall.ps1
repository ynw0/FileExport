[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $AppDir,
    [switch] $WithDatabase
)
throw '此旧版重装辅助脚本已停用。请直接运行新版安装包进行覆盖升级；如需删除全部本机 FileExport 数据，请通过 Windows 已安装应用执行彻底卸载。'
