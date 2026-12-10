#requires -Version 7
param(
    [Parameter(Mandatory)] [string] $InnoCompiler,
    [Parameter(Mandatory)] [string] $OutputDirectory
)
$ErrorActionPreference = 'Stop'
$compiler = (Get-Item -LiteralPath $InnoCompiler).FullName
$output = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $output -Force | Out-Null
$stage = Join-Path ([IO.Path]::GetTempPath()) ('fileexport-usb-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stage | Out-Null
$encoding = [Text.UTF8Encoding]::new($true)
try {
    foreach ($name in @('FileExportUsbProtection.iss','Enable-FileExportUsbProtection.ps1','PrivateUsbDeviceProvisioning.cs')) {
        [IO.File]::WriteAllText((Join-Path $stage $name),[IO.File]::ReadAllText((Join-Path $PSScriptRoot $name)),$encoding)
    }
    & $compiler "/DOutputFolder=$output" (Join-Path $stage 'FileExportUsbProtection.iss')
    if ($LASTEXITCODE -ne 0) { throw "介质配置包编译失败，退出码 $LASTEXITCODE。" }
    Get-Item -LiteralPath (Join-Path $output 'FileExport-USB-Protection.exe')
}
finally {
    $resolved = (Resolve-Path -LiteralPath $stage).Path
    if ($resolved -ieq [IO.Path]::GetFullPath($stage) -and
        (Split-Path -Leaf $resolved) -match '^fileexport-usb-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
