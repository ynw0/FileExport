[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $AppDir,
    [Parameter(Mandatory)] [string] $Payload,
    [Parameter(Mandatory)] [string] $PreviousVersion
)
$ErrorActionPreference = 'Stop'
$AppDir = (Get-Item -LiteralPath $AppDir).FullName
$Payload = (Get-Item -LiteralPath $Payload).FullName
$manifest = Get-Content -LiteralPath (Join-Path $Payload 'release.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if ([version]$manifest.version -lt [version]$PreviousVersion) { throw '不能用较早的安装包降级。' }
$server = Test-Path -LiteralPath (Join-Path $Payload 'server\Server.exe')
$services = @('FileExportStation','FileExportUsbProvisioner','FileExportScan','FileExportApi')
$running = @()
$backup = Join-Path $Payload '..\previous'
$changed = [Collections.Generic.List[string]]::new()
$applied = [Collections.Generic.List[string]]::new()

# 对安装介质和现有文件直接逐块比较，编译时间变化不会导致整套运行库被替换。
function Test-SameContent([string] $Source, [string] $Target) {
    if (!(Test-Path -LiteralPath $Target -PathType Leaf)) { return $false }
    $left = [IO.File]::OpenRead($Source)
    try {
        $right = [IO.File]::OpenRead($Target)
        try {
            if ($left.Length -ne $right.Length) { return $false }
            $a = New-Object byte[] 65536
            $b = New-Object byte[] 65536
            while (($count = $left.Read($a,0,$a.Length)) -gt 0) {
                if ($right.Read($b,0,$count) -ne $count -or ![Linq.Enumerable]::SequenceEqual($a,$b)) { return $false }
            }
            return $true
        } finally { $right.Dispose() }
    } finally { $left.Dispose() }
}

function Update-Database {
    $pg = Join-Path $env:ProgramFiles 'FileExportVM-PostgreSQL'
    $root = Join-Path $env:ProgramData 'FileExportVM'
    $current = (& (Join-Path $pg 'bin\postgres.exe') --version) -replace '^.*?([0-9]+\.[0-9]+).*$', '$1'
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

foreach ($file in Get-ChildItem -LiteralPath $Payload -Recurse -File) {
    $relative = $file.FullName.Substring($Payload.Length+1)
    if (!(Test-SameContent $file.FullName (Join-Path $AppDir $relative))) { $changed.Add($relative) }
}
$record = [ordered]@{ previous=$PreviousVersion; version=$manifest.version; installedAt=[DateTime]::UtcNow.ToString('o'); files=$changed }
$recordPath = Join-Path $AppDir 'upgrade-history'
New-Item -ItemType Directory -Path $recordPath,$backup -Force | Out-Null
try {
    if ($server) {
        $running = @($services | Where-Object { (Get-Service -Name $_).Status -eq 'Running' })
        foreach ($name in $running) { Stop-Service -Name $name -ErrorAction Stop }
        Update-Database
    }
    foreach ($relative in $changed) {
        $target = Join-Path $AppDir $relative
        $old = Join-Path $backup $relative
        New-Item -ItemType Directory -Path (Split-Path $target),(Split-Path $old) -Force | Out-Null
        if (Test-Path -LiteralPath $target) { Copy-Item -LiteralPath $target -Destination $old }
        $applied.Add($relative)
        Copy-Item -LiteralPath (Join-Path $Payload $relative) -Destination $target -Force
    }
    if ($server) {
        foreach ($name in 'FileExportApi','FileExportScan','FileExportUsbProvisioner','FileExportStation') {
            Start-Service -Name $name -ErrorAction Stop
        }
    }
    $record | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $recordPath "$($manifest.version)-$([DateTime]::UtcNow.Ticks).json") -Encoding UTF8
} catch {
    if ($applied.Count) {
        if ($server) { foreach ($name in $services) { Stop-Service -Name $name -ErrorAction SilentlyContinue } }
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
