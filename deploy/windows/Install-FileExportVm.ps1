[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $AppDir,
    [Parameter(Mandatory)] [string] $PostgreSqlInstaller,
    [switch] $ServerOnly
)
$ErrorActionPreference = 'Stop'
$consoleEncoding = [Text.UTF8Encoding]::new($false)
$outputWriter = [IO.StreamWriter]::new([Console]::OpenStandardOutput(),$consoleEncoding,1024,$true)
$errorWriter = [IO.StreamWriter]::new([Console]::OpenStandardError(),$consoleEncoding,1024,$true)
$outputWriter.AutoFlush = $true
$errorWriter.AutoFlush = $true
[Console]::SetOut($outputWriter)
[Console]::SetError($errorWriter)
$phase = 'preflight'
$privateValues = [System.Collections.Generic.List[string]]::new()
$transcriptStarted = $false
trap {
    $reason = $_.Exception.GetBaseException().Message
    foreach ($value in $privateValues) { $reason = $reason.Replace($value,'[redacted]') }
    [Console]::Error.WriteLine(('FILEEXPORT_ERROR: phase={0}; id={1}; {2}' -f $phase,$_.FullyQualifiedErrorId,$reason))
    exit 1
}

function Set-SetupPhase {
    param([string] $Name)
    $script:phase = $Name
    [Console]::WriteLine("FILEEXPORT_STEP: $Name")
}

Set-SetupPhase 'preflight'
$root = Join-Path $env:ProgramData 'FileExportVM'
$diagnostics = Join-Path $env:ProgramData 'FileExportDiagnostics'
$pgHome = Join-Path $env:ProgramFiles 'FileExportVM-PostgreSQL'
$pgData = Join-Path $root 'postgres'
$library = Join-Path $root 'library'
$stationData = Join-Path $root 'station'
$server = Join-Path $AppDir 'server\Server.exe'
$station = Join-Path $AppDir 'station\StationService.exe'
$port = 55432
$uri = 'https://localhost:7443'
$databaseService = 'FileExportVM-PostgreSQL'
$apiService = 'FileExportApi'
$scanService = 'FileExportScan'
$stationService = 'FileExportStation'
$usbProvisioner = 'FileExportUsbProvisioner'
$retained = Test-Path -LiteralPath (Join-Path $root 'retained-station.json')
if ($ServerOnly) { $retained = Test-Path -LiteralPath (Join-Path $root 'api.json') }
$serverServices = @($apiService,$scanService)
if (!$ServerOnly) { $serverServices += $stationService }
$serviceNames = @($databaseService,$apiService,$scanService,$stationService,$usbProvisioner)
$existingServices = @(Get-Service -Name $serviceNames -ErrorAction SilentlyContinue | Where-Object { $_ })
if (!$retained -and ((Test-Path -LiteralPath $pgHome) -or $existingServices)) {
    foreach ($service in $existingServices) { $service.Dispose() }
    throw '检测到旧版服务或数据库程序尚未完成卸载，请查看本次安装日志。'
}
foreach ($service in $existingServices) {
    try {
        # 上次恢复中断时服务可能已在运行，先停掉才能确认端口属于本次安装。
        if ($retained -and $service.Status -ne 'Stopped') {
            Stop-Service -Name $service.Name -ErrorAction Stop
            $service.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(30))
        }
    }
    finally { $service.Dispose() }
}
foreach ($usedPort in @($port,7443)) {
    if (Get-NetTCPConnection -State Listen -LocalPort $usedPort -ErrorAction SilentlyContinue) {
        throw "单机验收端口 $usedPort 已被占用。"
    }
}

function Set-PrivatePath {
    param([string] $Path, [string[]] $Accounts = @(), [string] $Rights = 'ReadAndExecute')
    $acl = Get-Acl -LiteralPath $Path
    $acl.SetAccessRuleProtection($true,$false)
    $admin = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-544')
    $system = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-18')
    $acl.SetOwner($admin)
    foreach ($rule in @($acl.Access)) { $acl.RemoveAccessRuleSpecific($rule) }
    $inherit = if ((Get-Item -LiteralPath $Path).PSIsContainer) { 'ContainerInherit,ObjectInherit' } else { 'None' }
    $namedAccounts = @($Accounts | Where-Object { ![string]::IsNullOrWhiteSpace($_) })
    foreach ($account in @($admin,$system) + $namedAccounts) {
        $permission = if ($account -is [System.Security.Principal.SecurityIdentifier]) { 'FullControl' } else { $Rights }
        $identity = if ($account -is [System.Security.Principal.IdentityReference]) { $account } else {
            [System.Security.Principal.NTAccount]::new($account)
        }
        $rule = [System.Security.AccessControl.FileSystemAccessRule]::new($identity,$permission,$inherit,'None','Allow')
        $acl.AddAccessRule($rule)
    }
    Set-Acl -LiteralPath $Path -AclObject $acl
}

function Write-Json {
    param([string] $Path, $Content, [string[]] $Accounts)
    $Content | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $Path -Encoding UTF8
    Set-PrivatePath -Path $Path -Accounts $Accounts
}

function Register-VirtualService {
    param([string] $Name, [string] $Executable, [string] $Arguments)
    $bin = '"' + $Executable + '" ' + $Arguments
    Set-SetupPhase "windows-services.$Name"
    New-FileExportVirtualService -Name $Name -BinaryPath $bin
}

function New-Secret {
    $secret = [Guid]::NewGuid().ToString('N') + [Guid]::NewGuid().ToString('N')
    $privateValues.Add($secret)
    return $secret
}

# 用已经拼好的命令行启动安装程序。不要走 Start-Process 的参数数组：
# Windows PowerShell 5.1 会原样拼接，PowerShell 7 会再次加引号，专用数据库就会装到默认目录。
function Start-HiddenProgram {
    param([Parameter(Mandatory)][string]$FilePath,[Parameter(Mandatory)][string]$Arguments)
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $FilePath
    $start.Arguments = $Arguments
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $process = [Diagnostics.Process]::Start($start)
    if ($null -eq $process) { throw "无法启动：$FilePath" }
    try {
        $process.WaitForExit()
        return $process.ExitCode
    }
    finally { $process.Dispose() }
}

function Test-ServicePresent {
    param([Parameter(Mandatory)][string]$Name)
    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if (!$service) { return $false }
    $service.Dispose()
    return $true
}

function Get-MigrationSecret {
    $upgradeKey = Join-Path $root 'migration.dpapi'
    if (!(Test-Path -LiteralPath $upgradeKey -PathType Leaf)) { throw '缺少受保护的数据库管理凭据。' }
    Add-Type -AssemblyName System.Security
    $secret = [Text.Encoding]::UTF8.GetString([Security.Cryptography.ProtectedData]::Unprotect(
        [IO.File]::ReadAllBytes($upgradeKey), $null, [Security.Cryptography.DataProtectionScope]::LocalMachine))
    $privateValues.Add($secret)
    return $secret
}

function Set-FileExportScanRecovery {
    $sc = Join-Path ([Environment]::SystemDirectory) 'sc.exe'
    & $sc failure $scanService 'reset=' '86400' 'actions=' 'restart/5000/restart/15000/restart/60000' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw '无法设置文件检测服务故障恢复。' }
    & $sc failureflag $scanService '1' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw '无法设置文件检测服务异常退出恢复。' }
}

function Wait-FileExportHttpsReady {
    param([Parameter(Mandatory)][string]$Uri)
    $ready = $false
    $lastFailure = ''
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    for ($attempt = 0; $attempt -lt 30 -and !$ready; $attempt++) {
        try {
            $request = [Net.HttpWebRequest]::CreateHttp("$Uri/health/ready")
            $request.Proxy = $null
            $request.AllowAutoRedirect = $false
            $request.Timeout = 2000
            $response = $request.GetResponse()
            try {
                $ready = [int]$response.StatusCode -eq 204
                if (!$ready) { $lastFailure = "HTTP $([int]$response.StatusCode)" }
            }
            finally { $response.Dispose() }
        }
        catch { $lastFailure = $_.Exception.GetBaseException().Message }
        if (!$ready) { Start-Sleep -Seconds 1 }
    }
    if (!$ready) {
        $status = (Get-Service -Name $apiService).Status
        throw "API 服务状态 $status。HTTPS 检查失败：$lastFailure"
    }
}

function Confirm-FileExportStationSeen {
    param(
        [Parameter(Mandatory)][string]$Psql,
        [Parameter(Mandatory)][string]$DatabaseSecret,
        [Parameter(Mandatory)][string]$StationId
    )
    $env:PGPASSWORD = $DatabaseSecret
    try {
        $confirmed = $false
        for ($attempt = 0; $attempt -lt 12 -and !$confirmed; $attempt++) {
            $result = & $Psql '-X' '-A' '-t' '-v' 'ON_ERROR_STOP=1' '-h' '127.0.0.1' '-p' $port '-U' 'postgres' '-d' 'fileexport' '-c' "SELECT EXISTS(SELECT 1 FROM station WHERE id='$StationId' AND last_seen_at > clock_timestamp()-interval '30 seconds');"
            if ($LASTEXITCODE -ne 0) { throw '无法核验输出服务认证状态。' }
            $confirmed = ($result -join '').Trim() -eq 't'
            if (!$confirmed) { Start-Sleep -Seconds 3 }
        }
        if (!$confirmed) { throw '输出服务尚未通过证书认证，请查看服务端和输出服务诊断日志。' }
    }
    finally { Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue }
}

function Assert-OrdinaryUsbStorageEnabled {
    # 通用版本保留普通 USB 存储驱动，其他 U 盘继续由终端安全软件管理。
    foreach ($service in @('USBSTOR','UASPStor')) {
        $path = "HKLM:\SYSTEM\CurrentControlSet\Services\$service"
        if (!(Test-Path -LiteralPath $path)) { continue }
        if ((Get-ItemProperty -LiteralPath $path -Name Start).Start -eq 4) {
            throw "通用 U 盘版本不能在已禁用 $service 的电脑上安装。请先恢复该驱动。"
        }
    }
}

if ($retained) {
    Set-SetupPhase 'restore-retained-data'
    $apiConfig=Join-Path $root 'api.json'
    $scanConfig=Join-Path $root 'scan.json'
    $stationConfig=Join-Path $root 'retained-station.json'
    if ($ServerOnly) { $stationConfig = $apiConfig }
    $psql = Join-Path $pgHome 'bin\psql.exe'
    foreach ($path in @($apiConfig,$scanConfig,$stationConfig,(Join-Path $root 'migration.dpapi'),(Join-Path $pgData 'PG_VERSION'),(Join-Path $pgHome 'bin\pg_ctl.exe'),$psql)) {
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "保留的数据不完整：$path" }
    }
if (!$ServerOnly) {
        $retainedStationId = [string](ConvertFrom-Json ([IO.File]::ReadAllText($stationConfig))).StationId
        if ($retainedStationId -notmatch '^[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$') {
            throw '保留的输出站编号无效。'
        }
}
    . (Join-Path $PSScriptRoot 'ServiceRegistration.ps1')
    . (Join-Path $PSScriptRoot 'WindowsServerIdentity.ps1')
    Initialize-FileExportEventLog
    if (!(Test-ServicePresent $databaseService)) {
        & (Join-Path $pgHome 'bin\pg_ctl.exe') register -N $databaseService -D $pgData -U 'NT AUTHORITY\NetworkService' -S auto
        if ($LASTEXITCODE -ne 0) { throw '无法恢复专用数据库服务。' }
    }
    if (!(Test-ServicePresent $apiService)) {
        Register-VirtualService $apiService $server ('--config "{0}"' -f $apiConfig)
    }
    if (!(Test-ServicePresent $scanService)) {
        Register-VirtualService $scanService $server ('scan --config "{0}"' -f $scanConfig)
    }
    if (!$ServerOnly) {
        Assert-OrdinaryUsbStorageEnabled
        if (!(Test-ServicePresent $stationService)) {
            & icacls.exe (Split-Path -Parent $station) '/setowner' '*S-1-5-32-544' '/T' '/Q' | Out-Null
            if ($LASTEXITCODE -ne 0) { throw '无法设置输出服务目录所有者。' }
            & (Join-Path $AppDir 'tools\Register-FileExportService.ps1') -Mode Station -Executable $station -StationData $stationData -ReuseStationData
        }
        elseif (!(Test-ServicePresent $usbProvisioner)) { throw '保留的输出配置服务缺失。请彻底卸载后重新安装。' }
        Copy-Item -LiteralPath $stationConfig -Destination (Join-Path $AppDir 'station\appsettings.json') -Force
        Set-PrivatePath -Path (Join-Path $AppDir 'station\appsettings.json') -Accounts @("NT SERVICE\$stationService")
    }
    & (Join-Path $PSScriptRoot 'Initialize-FileExportDiagnostics.ps1') -Services
    Set-FileExportScanRecovery
    if ($ServerOnly) { Update-FileExportHttpsCertificate -Root $root }
    foreach ($name in (@($databaseService) + $serverServices)) {
        $service = Get-Service -Name $name -ErrorAction SilentlyContinue
        if (!$service) { continue }
        try {
            Set-Service -Name $name -StartupType Automatic
            if ($service.Status -ne 'Running') { Start-Service -Name $name }
        }
        finally { $service.Dispose() }
    }
    if ($ServerOnly) {
        Copy-Item -LiteralPath (Join-Path $root 'vm-ca.cer') -Destination (Join-Path $AppDir 'FileExport-Root.cer')
        New-NetFirewallRule -Name FileExportHttps -DisplayName 'FileExport HTTPS' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 7443 -Profile Domain,Private -Program $server | Out-Null
    }
    Wait-FileExportHttpsReady $uri
    if (!$ServerOnly) {
        Confirm-FileExportStationSeen $psql (Get-MigrationSecret) $retainedStationId
        Assert-OrdinaryUsbStorageEnabled
        Remove-Item -LiteralPath $stationConfig -Force
    }
    exit 0
}

Set-SetupPhase 'data-directory'
if (Test-Path -LiteralPath $root) {
    # 上一次在配置初始 ACL 前失败时，可能只留下空目录。保留所有已有内容。
    $existing = Get-Item -LiteralPath $root -Force
    if (!$existing.PSIsContainer -or ($existing.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        (Get-ChildItem -LiteralPath $root -Force | Select-Object -First 1)) {
        throw '旧版数据尚未移入备份目录，或验收数据路径不是普通目录。'
    }
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        $owner = (Get-Acl -LiteralPath $root).GetOwner([Security.Principal.SecurityIdentifier]).Value
        if ($owner -notin @('S-1-5-18','S-1-5-32-544',$identity.User.Value)) {
            throw '上次留下的数据目录不属于当前管理员或系统，无法安全复用。'
        }
    }
    finally { $identity.Dispose() }
}
else { New-Item -ItemType Directory -Path $root | Out-Null }
Set-PrivatePath -Path $root
if (((Get-Item -LiteralPath $root -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    (Get-ChildItem -LiteralPath $root -Force | Select-Object -First 1)) {
    throw '验收根目录在初始化期间发生变化，保留现有内容并停止安装。'
}
# Diagnostics are optional: an unavailable log directory must not block installation.
try {
    & (Join-Path $PSScriptRoot 'Initialize-FileExportDiagnostics.ps1')
    Start-Transcript -LiteralPath (Join-Path $diagnostics ('Installer\setup-detail-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + $PID + '.log')) | Out-Null
    $transcriptStarted = $true
}
catch {
    [Console]::Error.WriteLine('FILEEXPORT_DIAGNOSTICS: installer transcript unavailable; continuing installation.')
}
Set-SetupPhase 'postgres-install'
$dbSecret = New-Secret
$apiSecret = New-Secret
$scanSecret = New-Secret
$optionFile = Join-Path $root 'postgres-install-options.txt'
[IO.File]::WriteAllLines($optionFile, [string[]]@(
    "prefix=$pgHome"
    "datadir=$pgData"
    "serverport=$port"
    "servicename=$databaseService"
    "superaccount=postgres"
    "superpassword=$dbSecret"
    'serviceaccount=NT AUTHORITY\NetworkService'
    'enable_acledit=1'
    'disable-components=pgAdmin,stackbuilder'
    'create_shortcuts=0'
), [Text.UTF8Encoding]::new($false))
Set-PrivatePath -Path $optionFile
try {
    # 选项文件路径不含空格，仍加引号，避免安装器把后续参数拼进路径。
    $exitCode = Start-HiddenProgram -FilePath $PostgreSqlInstaller -Arguments "--mode unattended --unattendedmodeui none --optionfile `"$optionFile`""
    if ($exitCode -ne 0 -or !(Test-Path -LiteralPath (Join-Path $pgHome 'bin\pg_ctl.exe') -PathType Leaf) -or !(Test-ServicePresent $databaseService)) {
        throw "PostgreSQL 初始化失败，退出码 $exitCode。专用目录或服务 $databaseService 未按选项文件创建。"
    }
}
finally { Remove-Item -LiteralPath $optionFile -ErrorAction SilentlyContinue }

# 只为专用实例后续的结构迁移保存机器加密凭据，访问权限限于管理员和系统。
Add-Type -AssemblyName System.Security
$upgradeKey = Join-Path $root 'migration.dpapi'
$protectedKey = [Security.Cryptography.ProtectedData]::Protect(
    [Text.Encoding]::UTF8.GetBytes($dbSecret), $null, [Security.Cryptography.DataProtectionScope]::LocalMachine)
[IO.File]::WriteAllBytes($upgradeKey,$protectedKey)
Set-PrivatePath -Path $upgradeKey

Set-SetupPhase 'database-schema'
$psql = Join-Path $pgHome 'bin\psql.exe'
$env:PGPASSWORD = $dbSecret
function Invoke-Sql {
    param([string] $Database, [string[]] $Arguments)
    & $psql '-X' '-v' 'ON_ERROR_STOP=1' '-h' '127.0.0.1' '-p' $port '-U' 'postgres' '-d' $Database @Arguments
    if ($LASTEXITCODE -ne 0) { throw "数据库 $Database 初始化失败。" }
}

try {
    Invoke-Sql postgres @('-c',"ALTER SYSTEM SET listen_addresses='127.0.0.1';")
    Restart-Service -Name $databaseService
    $roles = @"
CREATE ROLE fileexport_api LOGIN PASSWORD '$apiSecret';
CREATE ROLE fileexport_scan LOGIN PASSWORD '$scanSecret';
"@
    $roles | & $psql '-X' '-v' 'ON_ERROR_STOP=1' '-h' '127.0.0.1' '-p' $port '-U' 'postgres' '-d' 'postgres'
    if ($LASTEXITCODE -ne 0) { throw '无法创建应用数据库账号。' }
    Invoke-Sql postgres @('-c','CREATE DATABASE fileexport;')
    foreach ($migration in Get-ChildItem -LiteralPath (Join-Path $AppDir 'server\Migrations') -Filter '*.sql' | Sort-Object Name) {
        Invoke-Sql fileexport @('-f',$migration.FullName)
    }
    Invoke-Sql fileexport @('-c', @'
REVOKE ALL ON DATABASE fileexport FROM PUBLIC;
GRANT CONNECT ON DATABASE fileexport TO fileexport_api,fileexport_scan;
GRANT USAGE ON SCHEMA public TO fileexport_api,fileexport_scan;
GRANT SELECT,INSERT,UPDATE,DELETE ON ALL TABLES IN SCHEMA public TO fileexport_api;
GRANT USAGE,SELECT ON ALL SEQUENCES IN SCHEMA public TO fileexport_api,fileexport_scan;
GRANT SELECT,UPDATE ON export_request,request_file TO fileexport_scan;
GRANT SELECT,INSERT,UPDATE,DELETE ON scan_live_progress TO fileexport_scan;
GRANT INSERT ON workflow_audit,approval_notification TO fileexport_scan;
GRANT SELECT (request_id,occurred_at,action) ON workflow_audit TO fileexport_scan;
GRANT SELECT (id,request_id,binding_id) ON delivery TO fileexport_scan;
GRANT SELECT (id,released_at) ON media_binding TO fileexport_scan;
GRANT SELECT (id,succeeded) ON media_return TO fileexport_scan;
GRANT SELECT ON system_settings TO fileexport_scan;
GRANT SELECT,INSERT,UPDATE ON service_heartbeat TO fileexport_scan;
'@)
}
finally { Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue }

Set-SetupPhase 'local-certificates'
$ca = New-SelfSignedCertificate -Type Custom -Subject 'CN=FileExport VM Local CA' -CertStoreLocation 'Cert:\LocalMachine\My' -KeyUsage CertSign,CRLSign -TextExtension '2.5.29.19={critical}{text}ca=1&pathlength=0' -NotAfter (Get-Date).AddYears(2)
$caFile = Join-Path $root 'vm-ca.cer'
Export-Certificate -Cert $ca -FilePath $caFile | Out-Null
Import-Certificate -FilePath $caFile -CertStoreLocation 'Cert:\LocalMachine\Root' | Out-Null
$provider = 'Microsoft Software Key Storage Provider'
. (Join-Path $PSScriptRoot 'WindowsServerIdentity.ps1')
if ($ServerOnly) {
    $serverCertificate = New-FileExportHttpsCertificate -Authority $ca
} else {
    $serverCertificate = New-SelfSignedCertificate -Type SSLServerAuthentication -DnsName 'localhost' -Signer $ca -CertStoreLocation 'Cert:\LocalMachine\My' -Provider $provider -KeyAlgorithm RSA -KeyLength 2048 -KeyExportPolicy Exportable -NotAfter (Get-Date).AddYears(1)
}
if (!$ServerOnly) {
    $stationCertificate = New-SelfSignedCertificate -Type Custom -Subject 'CN=FileExport VM Station' -Signer $ca -CertStoreLocation 'Cert:\LocalMachine\My' -Provider $provider -KeyAlgorithm RSA -KeyLength 2048 -KeyUsage DigitalSignature -TextExtension '2.5.29.37={text}1.3.6.1.5.5.7.3.2' -NotAfter (Get-Date).AddYears(1)
    $stationCer = Join-Path $root 'station.cer'
    Export-Certificate -Cert $stationCertificate -FilePath $stationCer | Out-Null

    $requesterSecret = New-Secret
    $reviewerSecret = New-Secret
    $machine = [Guid]::NewGuid().ToString()
    Set-SetupPhase 'application-accounts'
    $env:ConnectionStrings__FileExport = "Host=127.0.0.1;Port=$port;Database=fileexport;Username=postgres;Password=$dbSecret"
    function Provision-User {
        param([string] $Login, [string] $Secret, [string[]] $Roles)
        $Secret | & $server provision user $Login @Roles
        if ($LASTEXITCODE -ne 0) { throw "无法初始化账号 $Login。" }
    }
    try {
        Provision-User 'applicant' $requesterSecret @('Applicant')
        Provision-User 'reviewer' $reviewerSecret @('Approver')
        & $server provision station $machine $stationCer
        if ($LASTEXITCODE -ne 0) { throw '无法登记本机输出站。' }
    }
    finally { Remove-Item Env:ConnectionStrings__FileExport -ErrorAction SilentlyContinue }
}
Set-SetupPhase 'windows-services'
. (Join-Path $PSScriptRoot 'ServiceRegistration.ps1')
. (Join-Path $PSScriptRoot 'WindowsServerIdentity.ps1')
Initialize-FileExportEventLog
$apiConfig = Join-Path $root 'api.json'
$scanConfig = Join-Path $root 'scan.json'
Register-VirtualService $apiService $server ('--config "{0}"' -f $apiConfig)
Register-VirtualService $scanService $server ('scan --config "{0}"' -f $scanConfig)
if (!$ServerOnly) {
    $stationFolder = Split-Path -Parent $station
    & icacls.exe $stationFolder '/setowner' '*S-1-5-32-544' '/T' '/Q' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw '无法设置输出服务发布目录的受信所有者。' }
    Set-SetupPhase 'windows-services.FileExportStation'
    & (Join-Path $AppDir 'tools\Register-FileExportService.ps1') -Mode Station -Executable $station -StationData $stationData
}
$apiAccount = "NT SERVICE\$apiService"
$scanAccount = "NT SERVICE\$scanService"
$stationAccount = "NT SERVICE\$stationService"
try {
    & (Join-Path $PSScriptRoot 'Initialize-FileExportDiagnostics.ps1') -Services
}
catch {
    [Console]::Error.WriteLine('FILEEXPORT_DIAGNOSTICS: service logs unavailable; continuing installation.')
}
$rootAcl = Get-Acl -LiteralPath $root
foreach ($serviceName in $serverServices) {
    # 服务可遍历根目录和读取根目录权限，子文件权限仍由各自的独立 ACL 决定。
    $access = [System.Security.AccessControl.FileSystemAccessRule]::new(
        "NT SERVICE\$serviceName",'ReadAndExecute','None','None','Allow')
    $rootAcl.AddAccessRule($access)
}
Set-Acl -LiteralPath $root -AclObject $rootAcl
New-Item -ItemType Directory -Path $library | Out-Null
Set-PrivatePath -Path $library -Accounts @($apiAccount,$scanAccount) -Rights 'Modify'
Set-SetupPhase 'windows-keys.FileExportApi'
Grant-FileExportCertificateKeyRead $serverCertificate $apiAccount

Write-Json $apiConfig @{
    ConnectionStrings=@{FileExport="Host=127.0.0.1;Port=$port;Database=fileexport;Username=fileexport_api;Password=$apiSecret"}
    FileLibrary=$library
    DiagnosticsDirectory=(Join-Path $diagnostics 'Api')
    WindowsHttpsCertificateThumbprint=$serverCertificate.Thumbprint
    StationEnrollment=[bool]$ServerOnly
    Kestrel=@{Endpoints=@{Https=@{Url=$(if ($ServerOnly) { 'https://0.0.0.0:7443' } else { $uri })}}}
} @($apiAccount)

$tools = @{
    OfficeConvert = Join-Path $AppDir 'server\Tools\LibreOffice\program\soffice.exe'
    PdfRaster = Join-Path $AppDir 'server\Tools\Poppler\Library\bin\pdftoppm.exe'
    Ocr = Join-Path $AppDir 'server\Tools\Tesseract\tesseract.exe'
}
Write-Json $scanConfig @{
    ConnectionStrings=@{FileExport="Host=127.0.0.1;Port=$port;Database=fileexport;Username=fileexport_scan;Password=$scanSecret"}
    FileLibrary=$library
    DiagnosticsDirectory=(Join-Path $diagnostics 'Scan')
    ScanTools=$tools
} @($scanAccount)

if (!$ServerOnly) {
    Set-SetupPhase 'windows-keys.FileExportStation'
    Grant-FileExportCertificateKeyRead $stationCertificate $stationAccount

    Write-Json (Join-Path $AppDir 'station\appsettings.json') @{
        StationId=$machine; ServerUrl="$uri/"; CertificateThumbprint=$stationCertificate.Thumbprint
        StationData=$stationData
        DiagnosticsDirectory=(Join-Path $diagnostics 'Station')
    } @($stationAccount)

    $accounts = Join-Path $root 'Accounts.txt'
    @(
        'FileExport 单机验收账号'
        "服务器：$uri"
        '管理员 admin：首次打开本机管理网页设置密码。'
        "账号 applicant（申请和领取）：$requesterSecret"
        "账号 reviewer（审批）：$reviewerSecret"
        '管理网页：https://localhost:7443/；初始化后可在网页管理用户与角色。'
    ) | Set-Content -LiteralPath $accounts -Encoding UTF8
    $installerIdentity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        # 验收账号只允许安装者读取，避免快捷方式受 UAC 的管理员组权限影响。
        Set-PrivatePath -Path $accounts -Accounts @($installerIdentity.Name) -Rights 'Read'
        $rootAcl = Get-Acl -LiteralPath $root
        $traverse = [Security.AccessControl.FileSystemAccessRule]::new(
            $installerIdentity.User,'Traverse,ReadAttributes','None','None','Allow')
        $rootAcl.AddAccessRule($traverse)
        Set-Acl -LiteralPath $root -AclObject $rootAcl
    }
    finally { $installerIdentity.Dispose() }
}
Set-SetupPhase 'service-readiness'
# 检测进程异常退出时由 Windows 拉起。管理员主动停止不在此列。
Set-FileExportScanRecovery
if ($ServerOnly) {
    Copy-Item -LiteralPath $caFile -Destination (Join-Path $AppDir 'FileExport-Root.cer')
    New-NetFirewallRule -Name FileExportHttps -DisplayName 'FileExport HTTPS' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 7443 -Profile Domain,Private -Program $server | Out-Null
}
foreach ($service in $serverServices) {
    Start-Service -Name $service
    Set-Service -Name $service -StartupType Automatic
}
Wait-FileExportHttpsReady $uri
if (!$ServerOnly) {
    Set-SetupPhase 'station-authentication'
    # 公开的健康检查不能证明输出站证书可用，再用数据库里的最近心跳确认。
    Confirm-FileExportStationSeen $psql $dbSecret $machine
    Set-SetupPhase 'usb-policy-verification'
    Assert-OrdinaryUsbStorageEnabled
}
if ($transcriptStarted) { Stop-Transcript | Out-Null }
