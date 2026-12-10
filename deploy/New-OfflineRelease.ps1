#requires -Version 7
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $NuGetSource,
    [Parameter(Mandatory)] [string] $OutputDirectory,
    [Parameter(Mandatory)] [ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+([.-][a-zA-Z0-9.-]+)?$')] [string] $Version
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$source = Get-Item -LiteralPath $NuGetSource
if (!$source.PSIsContainer) { throw 'NuGetSource 必须是本地离线包目录。' }
$destination = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $destination -Force | Out-Null
$release = Join-Path $destination "FileExport-$Version"
$archive = Join-Path $destination "FileExport-$Version.zip"
if (Test-Path -LiteralPath $archive) { throw '此版本的发布包已经存在。' }
New-Item -ItemType Directory -Path $release | Out-Null

function Publish-Component {
    param([string] $RelativeProject, [string] $Runtime, [string] $Target)
    $project = Join-Path $repo $RelativeProject
    $publishDirectory = Join-Path $release $Target
    & dotnet restore $project --source $source.FullName --runtime $Runtime -p:SelfContained=true -p:NuGetAudit=false
    if ($LASTEXITCODE -ne 0) { throw "还原 NuGet 包失败：$RelativeProject $Runtime" }
    & dotnet publish $project --configuration Release --runtime $Runtime --self-contained true --no-restore -p:Version=$Version --output $publishDirectory
    if ($LASTEXITCODE -ne 0) { throw "发布失败：$RelativeProject $Runtime" }
}

Publish-Component 'src/Server/Server.csproj' 'linux-x64' 'linux-x64/server'
Publish-Component 'src/Server/Server.csproj' 'win-x64' 'win-x64/server'
Publish-Component 'src/DesktopClient/DesktopClient.csproj' 'win-x64' 'win-x64/desktop'
Publish-Component 'src/StationService/StationService.csproj' 'win-x64' 'win-x64/station'
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'linux/file-export-api.service'),
    (Join-Path $PSScriptRoot 'linux/file-export-scan.service') -Destination (Join-Path $release 'linux-x64')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'windows/Register-FileExportService.ps1'),
    (Join-Path $PSScriptRoot 'windows/ServiceRegistration.ps1'),
    (Join-Path $PSScriptRoot 'windows/Set-FileExportUsbPolicy.ps1') -Destination (Join-Path $release 'win-x64')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot '部署与设备接入.md'),
    (Join-Path $PSScriptRoot 'FileExport-DataSnapshot.ps1') -Destination $release

# 现场数据库、证书、配置和介质组件单独受控交付。
[IO.Compression.ZipFile]::CreateFromDirectory($release, $archive, [IO.Compression.CompressionLevel]::Optimal, $true)
Get-Item -LiteralPath $archive
