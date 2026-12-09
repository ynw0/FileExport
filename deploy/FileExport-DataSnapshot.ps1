#requires -Version 7
[CmdletBinding(DefaultParameterSetName = 'Backup')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Backup')] [switch] $Backup,
    [Parameter(Mandatory, ParameterSetName = 'Restore')] [switch] $Restore,
    [Parameter(Mandatory)] [ValidatePattern('^[a-zA-Z0-9_.-]+$')] [string] $PostgresService,
    [Parameter(Mandatory)] [string] $FileLibrary,
    [Parameter(Mandatory)] [string] $SnapshotDirectory
)
$ErrorActionPreference = 'Stop'
$library = [IO.Path]::GetFullPath($FileLibrary)
$snapshot = [IO.Path]::GetFullPath($SnapshotDirectory)
$comparison = if ($IsWindows) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
$separator = [IO.Path]::DirectorySeparatorChar

function Assert-PlainPath {
    param([string] $Path)
    $directory = [IO.DirectoryInfo]::new($Path)
    while ($null -ne $directory) {
        if (Test-Path -LiteralPath $directory.FullName) {
            $item = Get-Item -LiteralPath $directory.FullName -Force
            if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw "路径包含链接或普通文件：$($directory.FullName)"
            }
        }
        $directory = $directory.Parent
    }
}

# 快照目录与业务库必须互相独立，避免复制到自身或覆盖在线文件。
if ($library.TrimEnd($separator).Equals($snapshot.TrimEnd($separator), $comparison) -or
    $snapshot.StartsWith($library.TrimEnd($separator) + $separator, $comparison) -or
    $library.StartsWith($snapshot.TrimEnd($separator) + $separator, $comparison)) {
    throw '快照目录和文件库目录必须相互独立。'
}
Assert-PlainPath $library
Assert-PlainPath $snapshot

$profile = "service=$PostgresService"
$archive = Join-Path $snapshot 'database.dump'
$payload = Join-Path $snapshot 'library'
$marker = Join-Path $snapshot 'snapshot.json'

function Copy-Library {
    param([string] $From, [string] $To)
    $item = Get-Item -LiteralPath $From
    if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw '文件库必须是实际目录。'
    }
    foreach ($child in Get-ChildItem -LiteralPath $From -Force) {
        if ($child.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "文件库包含不支持的链接 $($child.Name)。"
        }
        $target = Join-Path $To $child.Name
        if ($child.PSIsContainer) {
            New-Item -ItemType Directory -Path $target | Out-Null
            Copy-Library -From $child.FullName -To $target
        }
        else {
            [IO.File]::Copy($child.FullName, $target, $false)
        }
    }
}

if ($Backup) {
    # 依照部署步骤停 API 及扫描服务后采集，数据库与文件库使用同一静止窗口。
    New-Item -ItemType Directory -Path $snapshot | Out-Null
    New-Item -ItemType Directory -Path $payload | Out-Null
    & pg_dump "--dbname=$profile" '--format=custom' "--file=$archive"
    if ($LASTEXITCODE -ne 0) { throw '数据库备份失败。' }
    Copy-Library -From $library -To $payload
    [ordered]@{ format = 1; completedAtUtc = [DateTimeOffset]::UtcNow.ToString('O') } |
        ConvertTo-Json | Set-Content -LiteralPath $marker -Encoding utf8
    Get-Item -LiteralPath $marker
    return
}

if (!(Test-Path -LiteralPath $marker -PathType Leaf) -or
    (Get-Content -Raw -LiteralPath $marker | ConvertFrom-Json).format -ne 1 -or
    !(Test-Path -LiteralPath $archive -PathType Leaf) -or !(Test-Path -LiteralPath $payload -PathType Container)) {
    throw '快照不完整或版本不受支持。'
}
if (Test-Path -LiteralPath $library) { throw '恢复目标必须使用一个全新的文件库目录。' }
$relations = & psql "--dbname=$profile" --no-psqlrc --tuples-only --no-align --set=ON_ERROR_STOP=1 --command @'
SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
WHERE n.nspname NOT IN ('information_schema','pg_catalog')
  AND n.nspname NOT LIKE 'pg_toast%' AND c.relkind IN ('r','p','v','m','S','f')
'@
if ($LASTEXITCODE -ne 0 -or "$relations".Trim() -ne '0') { throw '恢复数据库须可访问且为空。' }

New-Item -ItemType Directory -Path $library | Out-Null
Copy-Library -From $payload -To $library
& pg_restore "--dbname=$profile" --exit-on-error --single-transaction --no-owner --no-privileges $archive
if ($LASTEXITCODE -ne 0) { throw '数据库恢复失败。' }
Get-Item -LiteralPath $library
