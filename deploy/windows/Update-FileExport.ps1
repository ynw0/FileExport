[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $AppDir,
    [Parameter(Mandatory)] [string] $Payload,
    [Parameter(Mandatory)] [string] $PreviousVersion,
    [switch] $Plan
)
$ErrorActionPreference = 'Stop'
$AppDir = (Get-Item -LiteralPath $AppDir).FullName
$Payload = (Get-Item -LiteralPath $Payload).FullName
$manifest = Get-Content -LiteralPath (Join-Path $Payload 'release.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if ([version]$manifest.version -lt [version]$PreviousVersion) { throw '不能用较早的安装包降级。' }
$server = Test-Path -LiteralPath (Join-Path $Payload 'server\Server.exe')
$output = Test-Path -LiteralPath (Join-Path $Payload 'station\StationService.exe')
$services = @()
if ($output) { $services += 'FileExportStation','FileExportUsbProvisioner' }
if ($server) { $services += 'FileExportScan','FileExportApi' }
$running = @()
$backup = Join-Path $Payload '..\previous'
$changed = [Collections.Generic.List[string]]::new()
$applied = [Collections.Generic.List[string]]::new()

function Get-DatabaseVersion {
    $binary = Join-Path $env:ProgramFiles 'FileExportVM-PostgreSQL\bin\postgres.exe'
    $version = & $binary --version
    if ($LASTEXITCODE -ne 0 -or $version -notmatch '(\d+\.\d+)') { throw '无法读取 PostgreSQL 版本。' }
    return [version]$Matches[1]
}

if ($Plan) {
    # 按发行组件检查版本、目录和文件长度，决定哪些独立压缩块需要解压。
    $notice = Join-Path $AppDir 'server\Tools\THIRD-PARTY.txt'
    $sameRelease = [IO.File]::Exists($notice) -and [IO.File]::ReadAllText($notice) -ceq $manifest.toolsRelease
    $needed = @{}
    foreach ($item in $manifest.files) {
        if ($item.path -notmatch '^server\\Tools\\([^\\]+)\\') { continue }
        $group = $Matches[1]
        if ($needed.ContainsKey($group)) { continue }
        $file = [IO.FileInfo]::new([IO.Path]::Combine($AppDir, $item.path))
        if (!$sameRelease -or !$file.Exists -or $file.Length -ne $item.bytes -or
            ($item.version -and [Diagnostics.FileVersionInfo]::GetVersionInfo($file.FullName).FileVersion -cne $item.version)) {
            $needed[$group] = $true
        }
    }
    foreach ($group in $needed.Keys) { Write-Output "BUNDLE=$group" }
    if ([version]$manifest.postgresql -gt (Get-DatabaseVersion)) { Write-Output 'BUNDLE=PostgreSQL' }
    Write-Output 'PLAN_OK'
    exit 0
}

# 文件比较复用内存缓冲区，避免反复分配大数组。
Add-Type -TypeDefinition @'
using System.IO;
public sealed class ReleaseComparer {
    private readonly byte[] left = new byte[262144];
    private readonly byte[] right = new byte[262144];
    public bool Same(string source, string target) {
        if (!File.Exists(target)) return false;
        using (var a = File.OpenRead(source))
        using (var b = File.OpenRead(target)) {
            if (a.Length != b.Length) return false;
            int count;
            while ((count = a.Read(left, 0, left.Length)) > 0) {
                if (b.Read(right, 0, count) != count) return false;
                for (int i = 0; i < count; ++i)
                    if (left[i] != right[i]) return false;
            }
            return true;
        }
    }
}
'@

function Update-Database {
    $pg = Join-Path $env:ProgramFiles 'FileExportVM-PostgreSQL'
    $root = Join-Path $env:ProgramData 'FileExportVM'
    $current = Get-DatabaseVersion
    $target = [version]$manifest.postgresql
    if ($target.Major -ne ([version]$current).Major) { throw 'PostgreSQL 跨主版本升级需要先执行 pg_upgrade。' }
    if ($target -gt [version]$current) {
        $installer = Join-Path $Payload 'tools\postgresql-installer.exe'
        $job = Start-Process -FilePath $installer -ArgumentList @('--mode','unattended','--unattendedmodeui','none',
            '--prefix',('"{0}"' -f $pg),'--datadir',('"{0}"' -f (Join-Path $root 'postgres')),
            '--servicename','FileExportVM-PostgreSQL','--serverport','55432') -Wait -PassThru -WindowStyle Hidden
        if ($job.ExitCode -ne 0) { throw "PostgreSQL 升级失败，退出码 $($job.ExitCode)。" }
        Start-Service FileExportVM-PostgreSQL
        $updated = & (Join-Path $pg 'bin\postgres.exe') --version
        if ($updated -notmatch [regex]::Escape($manifest.postgresql)) { throw '数据库引擎版本未更新。' }
    }
    $pending = @(Get-ChildItem -LiteralPath (Join-Path $Payload 'server\Migrations') -Filter '*.sql' |
        Where-Object { !(Test-Path -LiteralPath (Join-Path $AppDir ('server\Migrations\' + $_.Name))) } |
        Sort-Object Name)
    if (!$pending.Count) { return }
    # 旧安装没有保存数据库管理员密码，仅在确需新 SQL 时请求凭据。
    $upgradeKey = Join-Path $root 'migration.dpapi'
    $databaseUser = 'postgres'
    if (Test-Path -LiteralPath $upgradeKey -PathType Leaf) {
        Add-Type -AssemblyName System.Security
        $password = [Security.Cryptography.ProtectedData]::Unprotect(
            [IO.File]::ReadAllBytes($upgradeKey), $null, [Security.Cryptography.DataProtectionScope]::LocalMachine)
        $env:PGPASSWORD = [Text.Encoding]::UTF8.GetString($password)
    } else {
        $credential = Get-Credential -UserName postgres -Message '应用新增的 FileExport 数据库迁移'
        if (!$credential) { throw '数据库升级已取消。' }
        $databaseUser = $credential.UserName
        $env:PGPASSWORD = $credential.GetNetworkCredential().Password
    }
    try {
        $psql = Join-Path $pg 'bin\psql.exe'
        $arguments = @('-X','-w','-v','ON_ERROR_STOP=1','-h','127.0.0.1','-p','55432','-U',$databaseUser,'-d','fileexport')
        foreach ($migration in $pending) {
            $sql = Get-Content -LiteralPath $migration.FullName -Raw -Encoding UTF8
            $sql = $sql -replace '(?im)^\s*(BEGIN|COMMIT);\s*$', ''
            $key = $migration.Name.Replace("'","''")
            $batch = @"
BEGIN;
CREATE TABLE IF NOT EXISTS fileexport_migration(name text PRIMARY KEY, applied_at timestamptz DEFAULT now());
SELECT NOT EXISTS(SELECT 1 FROM fileexport_migration WHERE name='$key') AS pending \gset
\if :pending
$sql
INSERT INTO fileexport_migration(name) VALUES('$key');
\endif
COMMIT;
"@
            $scriptPath = Join-Path $backup 'migration.sql'
            [IO.File]::WriteAllText($scriptPath,$batch,[Text.UTF8Encoding]::new($false))
            & $psql @arguments -f $scriptPath
            if ($LASTEXITCODE -ne 0) { throw "迁移失败：$key" }
        }
    } finally { Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue }
}

$comparer = [ReleaseComparer]::new()
$files = [IO.Directory]::GetFiles($Payload, '*', [IO.SearchOption]::AllDirectories)
$index = 0
foreach ($file in $files) {
    $relative = $file.Substring($Payload.Length+1)
    if (!$comparer.Same($file, [IO.Path]::Combine($AppDir,$relative))) { $changed.Add($relative) }
    $index++
    if ($index % 100 -eq 0 -or $index -eq $files.Length) { Write-Output "COMPARE=$index/$($files.Length)" }
}
$record = [ordered]@{ previous=$PreviousVersion; version=$manifest.version; installedAt=[DateTime]::UtcNow.ToString('o'); files=$changed }
$recordPath = Join-Path $AppDir 'upgrade-history'
New-Item -ItemType Directory -Path $recordPath,$backup -Force | Out-Null
$restart = ($server -or $output) -and ($changed.Contains('client-site.json') -or ($changed -match '^(server|station)\\').Count -gt 0 -or [IO.File]::Exists((Join-Path $Payload 'tools\postgresql-installer.exe')))
try {
    if ($restart) {
        Write-Output 'STEP=STOP'
        $running = @($services | Where-Object { (Get-Service -Name $_).Status -eq 'Running' })
        foreach ($name in $running) { Stop-Service -Name $name -ErrorAction Stop }
        if ($server) { Write-Output 'STEP=DATABASE'; Update-Database }
    }
    foreach ($relative in $changed) {
        Write-Output "COPY=$($applied.Count+1)/$($changed.Count)"
        $target = Join-Path $AppDir $relative
        $old = Join-Path $backup $relative
        New-Item -ItemType Directory -Path (Split-Path $target),(Split-Path $old) -Force | Out-Null
        if (Test-Path -LiteralPath $target) { Copy-Item -LiteralPath $target -Destination $old }
        $applied.Add($relative)
        Copy-Item -LiteralPath (Join-Path $Payload $relative) -Destination $target -Force
    }
    if ($output -and !$server) {
        . (Join-Path $AppDir 'tools\ServiceRegistration.ps1')
        Grant-FileExportRootRead -Path (Join-Path $env:ProgramData 'FileExportVM') -ServiceNames 'FileExportStation'
    }
    if ($server -and !$output) {
        . (Join-Path $AppDir 'tools\WindowsServerIdentity.ps1')
        Install-FileExportHttpsRules -ServerPath (Join-Path $AppDir 'server\Server.exe')
        if ($restart) { Update-FileExportHttpsCertificate -Root (Join-Path $env:ProgramData 'FileExportVM') }
    }
    # 上次安装可能在服务注册后启动失败。仅更新脚本时也要启动已停止的自动服务。
    $startServices = @()
    if ($restart) {
        if ($server -and !$output) {
            . (Join-Path $AppDir 'tools\WindowsServerIdentity.ps1')
            Update-FileExportHttpsCertificate -Root (Join-Path $env:ProgramData 'FileExportVM')
        }
        $startServices = $services.Clone()
    } elseif ($output -and !$server) {
        $startServices = @($services | Where-Object {
            $service = Get-Service -Name $_ -ErrorAction Stop
            $service.Status -eq 'Stopped' -and $service.StartType -eq 'Automatic'
        })
    }
    if ($startServices.Count) {
        Write-Output 'STEP=START'
        [array]::Reverse($startServices)
        foreach ($name in $startServices) {
            Start-Service -Name $name -ErrorAction Stop
        }
    }
    $record | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $recordPath "$($manifest.version)-$([DateTime]::UtcNow.Ticks).json") -Encoding UTF8
} catch {
    if ($applied.Count) {
        if ($restart) { foreach ($name in $services) { Stop-Service -Name $name -ErrorAction SilentlyContinue } }
        foreach ($relative in $applied) {
            $target = Join-Path $AppDir $relative
            $old = Join-Path $backup $relative
            if (Test-Path -LiteralPath $old) { Copy-Item -LiteralPath $old -Destination $target -Force }
            elseif (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Force }
        }
    }
    foreach ($name in $running) { Start-Service -Name $name -ErrorAction SilentlyContinue }
    throw
}
