#requires -Version 7
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $InnoCompiler,
    [Parameter(Mandatory)] [string] $PublishedPayload,
    [string] $PostgreSqlInstaller,
    [ValidateSet("All","Client","Server")] [string] $Target = "All",
    [Parameter(Mandatory)] [string] $OutputDirectory,
    [ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')] [string] $Version = '0.2.29',
    [ValidatePattern('^[0-9]+\.[0-9]+$')] [string] $PostgresVersion = '17.12'
)
$ErrorActionPreference = 'Stop'
$compiler = (Get-Item -LiteralPath $InnoCompiler).FullName
$postgres = ''
if ($Target -ne 'Client') { $postgres = (Get-Item -LiteralPath $PostgreSqlInstaller).FullName }
$payload = (Get-Item -LiteralPath $PublishedPayload).FullName
$output = [IO.Path]::GetFullPath($OutputDirectory)
foreach ($entry in @('desktop/DesktopClient.exe','desktop/office.ico','station/StationService.exe','desktop/coreclr.dll','station/coreclr.dll')) {
    if (!(Test-Path -LiteralPath (Join-Path $payload $entry) -PathType Leaf)) { throw "缺少客户端文件：$entry" }
}
$toolsRelease = ''
if ($Target -ne 'Client') {
    foreach ($entry in @('server/Server.exe','server/Migrations/008_management.sql','server/Migrations/012_advisory_scan.sql','server/Migrations/013_review_download.sql','server/Migrations/014_review_workflow.sql','server/Migrations/016_restore_review.sql','server/Migrations/017_export_disk_instance.sql','server/playwright.ps1','server/wwwroot/index.html','server/wwwroot/admin.js',
        'server/coreclr.dll',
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
    $toolsRelease = [IO.File]::ReadAllText((Join-Path $payload 'server/Tools/THIRD-PARTY.txt'))
}
New-Item -ItemType Directory -Path $output -Force | Out-Null
$clients = Join-Path $output 'Downloads'
New-Item -ItemType Directory -Path $clients -Force | Out-Null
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
[ordered]@{version=$Version; postgresql=$PostgresVersion; toolsRelease=$toolsRelease; files=$inventory} |
    ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $stage 'release.json') -Encoding utf8
try {
    # 服务端内嵌同一次编译的客户端，用户从网页领取配置后的安装包。
    $editions = @('Client')
    if ($Target -ne 'Client') { $editions += 'Server' }
    if ($Target -eq 'All') { $editions += 'VM' }
    foreach ($edition in $editions) {
        $destination = if ($edition -eq 'Client') { $clients } else { $output }
        $defines = @("/DEdition=$edition", "/DClients=$clients", "/DAppVersion=$Version", "/DPayload=$payload", "/DOutputFolder=$destination")
        if ($edition -ne 'Client') { $defines += "/DPostgreSqlInstaller=$postgres" }
        & $compiler '/Qp' @defines (Join-Path $stage 'FileExportSetup.iss')
        if ($LASTEXITCODE -ne 0) { throw "$edition 编译失败，退出码 $LASTEXITCODE。" }
        $name = if ($edition -eq 'VM') { "FileExport-Setup-x64-$Version.exe" } else { "FileExport-$edition-x64-$Version.exe" }
        $package = Join-Path $destination $name
        if ($edition -eq 'Client') {
            # 与服务端下载目录一致，客户端单独制包后也可直接部署。
            $template = Join-Path $clients 'client.exe'
            [IO.File]::Move($package, $template, $true)
            $package = $template
        }
        Get-Item -LiteralPath $package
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
