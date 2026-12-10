#requires -Version 7
param(
    [Parameter(Mandatory)] [string] $InnoCompiler,
    [Parameter(Mandatory)] [string] $PatchedAssembly,
    [Parameter(Mandatory)] [string] $OutputDirectory
)
$ErrorActionPreference = 'Stop'
$dll = (Get-Item -LiteralPath $PatchedAssembly).FullName
$compiler = (Get-Item -LiteralPath $InnoCompiler).FullName
$output = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $output -Force | Out-Null
$stage = Join-Path ([IO.Path]::GetTempPath()) ('fileexport-repair-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stage | Out-Null
$encoding = [Text.UTF8Encoding]::new($true)
try {
    foreach ($name in @('FileExportServerRepair.iss','Repair-FileExportServer.ps1','WindowsServerIdentity.ps1')) {
        [IO.File]::WriteAllText((Join-Path $stage $name),[IO.File]::ReadAllText((Join-Path $PSScriptRoot $name)),$encoding)
    }
    & $compiler "/DPatchedAssembly=$dll" "/DOutputFolder=$output" (Join-Path $stage 'FileExportServerRepair.iss')
    if ($LASTEXITCODE -ne 0) { throw "修复包编译失败，退出码 $LASTEXITCODE。" }
    Get-Item -LiteralPath (Join-Path $output 'FileExport-Server-Repair.exe')
}
finally {
    $resolved = (Resolve-Path -LiteralPath $stage).Path
    if ($resolved -ieq [IO.Path]::GetFullPath($stage) -and
        (Split-Path -Leaf $resolved) -match '^fileexport-repair-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
