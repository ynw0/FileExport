#requires -Version 7
param(
    [Parameter(Mandatory)] [string] $WdkLayout,
    [Parameter(Mandatory)] [string] $WindowsSdk,
    [Parameter(Mandatory)] [string] $Msvc,
    [Parameter(Mandatory)] [string] $OutputDirectory
)
$ErrorActionPreference = 'Stop'
$compiler = Join-Path $Msvc 'cl.exe'
$linker = Join-Path $Msvc 'link.exe'
$kernelHeaders = Join-Path $WdkLayout 'Include/10.0.28000.0/km'
$kernelLibraries = Join-Path $WdkLayout 'Lib/10.0.28000.0/km/x64'
$sharedHeaders = Join-Path $WindowsSdk 'Include/10.0.28000.0/shared'
$ucrtHeaders = Join-Path $WindowsSdk 'Include/10.0.28000.0/ucrt'
$compilerHeaders = Join-Path ([IO.Path]::GetFullPath((Join-Path $Msvc '../../..'))) 'include'
$output = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $output -Force | Out-Null
$compileArgs = @('/nologo','/c','/kernel','/GS','/Zl','/O2','/W4','/utf-8','/D_AMD64_','/DAMD64','/D_WIN32_WINNT=0x0A00',
    "/I$kernelHeaders", "/I$sharedHeaders", "/I$compilerHeaders", "/I$ucrtHeaders")
foreach ($sourceName in @('GuardCommon', 'FileFilter', 'DiskFilter')) {
    $objectPath = Join-Path $output "$sourceName.obj"
    & $compiler @compileArgs "/Fo$objectPath" (Join-Path $PSScriptRoot "$sourceName.c")
    if ($LASTEXITCODE -ne 0) { throw "$sourceName 编译失败。" }
}

$linkArgs = @('/nologo','/subsystem:native','/driver','/machine:x64','/entry:GsDriverEntry','/nodefaultlib','/integritycheck',
    (Join-Path $output 'GuardCommon.obj'), (Join-Path $kernelLibraries 'ntoskrnl.lib'),
    (Join-Path $kernelLibraries 'BufferOverflowK.lib'))
$driverSources = [ordered]@{ FileExportNtfsFilter = 'FileFilter'; FileExportStorageFilter = 'DiskFilter' }
foreach ($driver in $driverSources.Keys) {
    $driverPath = Join-Path $output "$driver.sys"
    $driverObject = Join-Path $output ($driverSources[$driver] + '.obj')
    $driverLibraries = @()
    if ($driverSources[$driver] -eq 'FileFilter') {
        $driverLibraries += Join-Path $kernelLibraries 'fltMgr.lib'
    }
    & $linker @linkArgs @driverLibraries "/out:$driverPath" $driverObject
    if ($LASTEXITCODE -ne 0) { throw "$driver 链接失败。" }
    Get-Item -LiteralPath $driverPath
}
