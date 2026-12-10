[CmdletBinding()]
param([Parameter(Mandatory)] [string] $PatchedAssembly)
$ErrorActionPreference = 'Stop'
$encoding = [Text.UTF8Encoding]::new($false)
$writer = [IO.StreamWriter]::new([Console]::OpenStandardOutput(),$encoding,1024,$true)
$writer.AutoFlush = $true
[Console]::SetOut($writer)
trap {
    [Console]::WriteLine('REPAIR_FAILED: ' + $_.Exception.GetBaseException().Message)
    exit 1
}

. (Join-Path $PSScriptRoot 'WindowsServerIdentity.ps1')
$api = 'FileExportApi'
$scan = 'FileExportScan'
$apiServiceKey = "HKLM:\SYSTEM\CurrentControlSet\Services\$api"
$record = Get-ItemProperty -LiteralPath $apiServiceKey -Name ImagePath,ObjectName
if ($record.ObjectName -ine "NT SERVICE\$api" -or
    $record.ImagePath -notmatch '^"([^"]+\\Server\.exe)"\s+--config\s+"([^"]+)"$') {
    throw '没有找到一体化验收包安装的 API 服务。'
}
$serverExe = $Matches[1]
$configPath = $Matches[2]
$serverAssembly = Join-Path (Split-Path -Parent $serverExe) 'Server.dll'
$scanServicePath = (Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$scan" -Name ImagePath).ImagePath
if (!$scanServicePath.StartsWith(('"{0}" scan ' -f $serverExe),[StringComparison]::OrdinalIgnoreCase)) {
    throw '扫描服务和 API 使用了不同的发布目录。'
}
$settings = Get-Content -Raw -LiteralPath $configPath | ConvertFrom-Json
$endpoint = $settings.Kestrel.Endpoints.Https
if (!$endpoint.Url -or !([uri]$endpoint.Url).IsLoopback) { throw '该修复包仅用于单机验收服务。' }

# 从原 PFX 确认已安装证书的身份，保留原信任关系及服务器地址。
$thumbprint = $settings.WindowsHttpsCertificateThumbprint
if (!$thumbprint) {
    $sourceCert = [Security.Cryptography.X509Certificates.X509Certificate2]::new(
        $endpoint.Certificate.Path, $endpoint.Certificate.Password,
        [Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
    try { $thumbprint = $sourceCert.Thumbprint }
    finally { $sourceCert.Dispose() }
}
$machineCertificate = Get-Item -LiteralPath "Cert:\LocalMachine\My\$thumbprint"

Initialize-FileExportEventLog
Grant-FileExportCertificateKeyRead $machineCertificate "NT SERVICE\$api"
$settings | Add-Member -NotePropertyName WindowsHttpsCertificateThumbprint -NotePropertyValue $thumbprint -Force
$endpoint.PSObject.Properties.Remove('Certificate')

$stamp = [Guid]::NewGuid().ToString('N').Substring(0,8)
$configPending = "$configPath.repair-$stamp"
$assemblyPending = "$serverAssembly.repair-$stamp"
[IO.File]::WriteAllText($configPending, ($settings | ConvertTo-Json -Depth 15), $encoding)
Set-Acl -LiteralPath $configPending -AclObject (Get-Acl -LiteralPath $configPath)
[IO.File]::Copy($PatchedAssembly,$assemblyPending)

foreach ($service in Get-Service -Name $api,$scan) {
    if ($service.Status -ne 'Stopped') { Stop-Service -Name $service.Name }
}
[IO.File]::Replace($assemblyPending,$serverAssembly,"$serverAssembly.before-$stamp")
[IO.File]::Replace($configPending,$configPath,"$configPath.before-$stamp")

$startedAt = Get-Date
try {
    Start-Service -Name $scan
    Start-Service -Name $api
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    for ($attempt = 0; $attempt -lt 12; $attempt++) {
        if ((Get-Service -Name $api).Status -eq 'Stopped') { break }
        try {
            $request = [Net.HttpWebRequest]::CreateHttp($endpoint.Url.TrimEnd('/') + '/health/ready')
            $request.Proxy = $null
            $request.Timeout = 2000
            $reply = $request.GetResponse()
            try {
                if ([int]$reply.StatusCode -eq 204) {
                    [Console]::WriteLine('REPAIR_READY: API HTTP 204')
                    exit 0
                }
            }
            finally { $reply.Dispose() }
        }
        catch { $probeError = $_.Exception.GetBaseException().Message }
        Start-Sleep -Seconds 1
    }
}
catch { $probeError = $_.Exception.GetBaseException().Message }

# 返回本次启动的真实错误，避免让事件源异常继续遮住应用错误。
$event = Get-WinEvent -FilterHashtable @{
    LogName='Application'; ProviderName='FileExport-Api'; StartTime=$startedAt; Level=@(1,2)
} -MaxEvents 1 -ErrorAction SilentlyContinue
$startupError = if ($event) { ($event.Message -split '\r?\n' | Where-Object { $_ -match 'Exception|Error' } | Select-Object -First 1) } else { $probeError }
if (!$startupError) { $startupError = 'API 未返回 HTTP 204。' }
$startupError = $startupError -replace '(?i)(password|pwd)(\s*[=:]\s*)[^;\s]+','$1$2[redacted]'
throw $startupError
