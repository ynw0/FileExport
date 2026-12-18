#requires -Version 7
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $InnoCompiler,
    [Parameter(Mandatory)] [string] $PublishedPayload,
    [Parameter(Mandatory)] [string] $PostgreSqlInstaller,
    [Parameter(Mandatory)] [string] $OutputDirectory,
    [ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')] [string] $Version = '0.2.23',
    [ValidatePattern('^[0-9]+\.[0-9]+$')] [string] $PostgresVersion = '17.12'
)
$ErrorActionPreference = 'Stop'
$compiler = (Get-Item -LiteralPath $InnoCompiler).FullName
$postgres = (Get-Item -LiteralPath $PostgreSqlInstaller).FullName
$payload = (Get-Item -LiteralPath $PublishedPayload).FullName
$output = [IO.Path]::GetFullPath($OutputDirectory)
foreach ($entry in @('server/Server.exe','server/Migrations/008_management.sql','server/Migrations/012_advisory_scan.sql','server/Migrations/013_review_download.sql','server/Migrations/014_review_workflow.sql','server/Migrations/016_restore_review.sql','server/playwright.ps1','server/wwwroot/index.html','server/wwwroot/admin.js',
    'desktop/DesktopClient.exe','station/StationService.exe','server/coreclr.dll','desktop/coreclr.dll','station/coreclr.dll',
    'server/Tools/LibreOffice/program/soffice.exe','server/Tools/Poppler/Library/bin/pdftoppm.exe',
    'server/Tools/Tesseract/tesseract.exe','server/Tools/Tesseract/tessdata/chi_sim.traineddata',
    'server/Tools/Tesseract/tessdata/eng.traineddata')) {
    if (!(Test-Path -LiteralPath (Join-Path $payload $entry) -PathType Leaf)) {
        throw "发布目录未包含自带 .NET 运行时的 Windows 文件：$entry"
    }
}
if (!(Get-ChildItem -LiteralPath (Join-Path $payload 'server/Tools/Browser') -File -Recurse | Where-Object {$_.Name -in @('chrome-headless-shell.exe','headless_shell.exe')} | Select-Object -First 1)) {
    throw '发布目录缺少内置网页渲染程序。'
}
$signature = Get-AuthenticodeSignature -LiteralPath $postgres
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'EnterpriseDB') {
    throw '需要 EDB 签名有效的 PostgreSQL Windows 安装程序。'
}
New-Item -ItemType Directory -Path $output -Force | Out-Null
if (Test-Path -LiteralPath (Join-Path $output "FileExport-Setup-x64-$Version.exe")) {
    throw '相同版本的安装包已存在，请指定新版本或空的输出目录。'
}
$buildRoot = Join-Path ([IO.Path]::GetTempPath()) ("fileexport-iss-" + [Guid]::NewGuid().ToString('N'))
$stage = Join-Path $buildRoot 'windows'
New-Item -ItemType Directory -Path $stage | Out-Null
$utf8Bom = [Text.UTF8Encoding]::new($true)
foreach ($script in @('FileExportSetup.iss','Read-ClientSite.ps1','Install-FileExportVm.ps1','Install-Output.ps1','Register-FileExportService.ps1',
    'ServiceRegistration.ps1','WindowsServerIdentity.ps1','Set-FileExportUsbPolicy.ps1','Initialize-FileExportDiagnostics.ps1','Update-FileExport.ps1','Uninstall-FileExport.ps1')) {
    $contents = [IO.File]::ReadAllText((Join-Path $PSScriptRoot $script))
    [IO.File]::WriteAllText((Join-Path $stage $script), $contents, $utf8Bom)
}
Copy-Item -LiteralPath (Join-Path (Split-Path -Parent $PSScriptRoot) '部署与设备接入.md') -Destination $buildRoot

# 完整清单随包发布，升级时按本机已安装版本生成实际变化列表。
$inventory = foreach ($file in Get-ChildItem -LiteralPath $payload -File -Recurse) {
    $relative = [IO.Path]::GetRelativePath($payload, $file.FullName)
    $item = [ordered]@{ path = $relative; bytes = $file.Length }
    if ($relative.StartsWith('server\Tools\') -and $file.Extension -in '.exe','.dll') {
        $item.version = $file.VersionInfo.FileVersion
    }
    $item
}
[ordered]@{version=$Version; postgresql=$PostgresVersion; toolsRelease=[IO.File]::ReadAllText((Join-Path $payload 'server/Tools/THIRD-PARTY.txt')); files=$inventory} |
    ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $stage 'release.json') -Encoding utf8
try {
    foreach ($edition in 'Office','Output','Server','VM') {
        $prefix = if ($edition -eq 'VM') { 'FileExport' } else { "FileExport-$edition" }
        & $compiler '/Qp' "/DEdition=$edition" "/DClients=$output" "/DAppVersion=$Version" "/DPayload=$payload" "/DPostgreSqlInstaller=$postgres" "/DOutputFolder=$output" (Join-Path $stage 'FileExportSetup.iss')
        if ($LASTEXITCODE -ne 0) { throw "$edition 编译失败，退出码 $LASTEXITCODE。" }
        $name = if ($edition -eq 'VM') { "FileExport-Setup-x64-$Version.exe" } else { "$prefix-x64-$Version.exe" }
        Get-Item -LiteralPath (Join-Path $output $name)
    }
}
finally {
    $tempParent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
    $resolved = (Resolve-Path -LiteralPath $buildRoot).Path
    if ($resolved -ieq [IO.Path]::GetFullPath($buildRoot) -and $resolved.StartsWith($tempParent, [StringComparison]::OrdinalIgnoreCase) -and
        (Split-Path -Leaf $resolved) -match '^fileexport-iss-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
