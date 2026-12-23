[CmdletBinding()]
param([Parameter(Mandatory)][string]$AppDir, [Parameter(Mandatory)][uri]$ServerUrl)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ServiceRegistration.ps1')
Initialize-SetupOutput
trap {
    [Console]::Error.WriteLine(('FILEEXPORT_ERROR: phase={0}; id={1}; {2}' -f $phase,$_.FullyQualifiedErrorId,$_.Exception.GetBaseException().Message))
    exit 1
}
Set-SetupPhase '检查服务器连接'
if (!$ServerUrl.IsAbsoluteUri -or $ServerUrl.Scheme -ne 'https' -or $ServerUrl.UserInfo -or
    $ServerUrl.PathAndQuery -ne '/' -or $ServerUrl.Fragment) { throw '请输入服务器 HTTPS 根地址。' }
# 在更改设备策略前确认服务端可连接且证书已受信。
if (Test-Path -LiteralPath (Join-Path $AppDir 'client-site.json')) {
    & (Join-Path $AppDir 'station\StationService.exe') --check-site
    if ($LASTEXITCODE) { throw '无法连接安装包指定的 HTTPS 站点，请核对网络和服务器状态。' }
} else {
    Invoke-WebRequest -UseBasicParsing -Uri ([uri]::new($ServerUrl,'health/ready')) -TimeoutSec 15 -MaximumRedirection 0 | Out-Null
}
Set-SetupPhase '配置输出服务身份'
$root = Join-Path $env:ProgramData 'FileExportVM'
$data = Join-Path $root 'station'
$folder = Join-Path $AppDir 'station'
$settings = Join-Path $folder 'appsettings.json'
$retained = Join-Path $root 'retained-station.json'
$reuse = Test-Path -LiteralPath $retained
$account = 'NT SERVICE\FileExportStation'
if ($reuse) {
    $config = Get-Content -LiteralPath $retained -Raw -Encoding UTF8 | ConvertFrom-Json
    if ([uri]$config.ServerUrl -ne $ServerUrl) { throw '保留数据属于另一台服务器，请核对服务器地址。' }
    $cert = Get-Item -LiteralPath ('Cert:\LocalMachine\My\' + $config.CertificateThumbprint)
} else {
    $cert = New-SelfSignedCertificate -Type Custom -Subject ('CN=FileExport Output ' + $env:COMPUTERNAME) -CertStoreLocation 'Cert:\LocalMachine\My' -Provider 'Microsoft Software Key Storage Provider' -KeyAlgorithm RSA -KeyLength 2048 -KeyUsage DigitalSignature -KeyExportPolicy NonExportable -TextExtension '2.5.29.37={text}1.3.6.1.5.5.7.3.2' -NotAfter (Get-Date).AddYears(3)
    $config = @{
        StationId=[guid]::NewGuid().ToString()
        ServerUrl=$ServerUrl.AbsoluteUri
        CertificateThumbprint=$cert.Thumbprint
        StationData=$data
        DiagnosticsDirectory=(Join-Path $env:ProgramData 'FileExportDiagnostics\Station')
    }
}
Set-SetupPhase '配置输出服务目录'
# 保存本机安装使用过的证书指纹，彻底卸载时不按证书名称批量删除。
$certKey = 'HKLM:\SOFTWARE\FileExport\StationCertificates'
if (!(Test-Path -LiteralPath $certKey)) { New-Item -Path $certKey -Force | Out-Null }
New-ItemProperty -LiteralPath $certKey -Name $cert.Thumbprint -Value $config.StationId -PropertyType String -Force | Out-Null
New-Item -ItemType Directory -Path $root -Force | Out-Null
& icacls.exe $root /setowner '*S-1-5-32-544' | Out-Null
if ($LASTEXITCODE) { throw '无法设置输出服务数据目录所有者。' }
& icacls.exe $root /inheritance:r /grant:r '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' | Out-Null
if ($LASTEXITCODE) { throw '无法设置输出服务数据目录权限。' }
& icacls.exe $folder /setowner '*S-1-5-32-544' /T /Q | Out-Null
if ($LASTEXITCODE) { throw '无法设置输出服务目录所有者。' }
Set-SetupPhase '注册输出服务'
& (Join-Path $PSScriptRoot 'Register-FileExportService.ps1') -Mode Station -Executable (Join-Path $folder 'StationService.exe') -StationData $data -ReuseStationData:$reuse
Set-SetupPhase '授予输出服务权限'
Grant-FileExportRootRead -Path $root -ServiceNames 'FileExportStation'
. (Join-Path $PSScriptRoot 'WindowsServerIdentity.ps1')
Grant-FileExportCertificateKeyRead $cert $account
& (Join-Path $PSScriptRoot 'Initialize-FileExportDiagnostics.ps1') -Services
$config | ConvertTo-Json | Set-Content -LiteralPath $settings -Encoding UTF8
& icacls.exe $settings /inheritance:r /grant:r '*S-1-5-32-544:F' '*S-1-5-18:F' 'NT SERVICE\FileExportStation:R' | Out-Null
if ($LASTEXITCODE) { throw '无法保护输出服务设置。' }
Set-SetupPhase '启动 FileExportStation'
Set-Service FileExportStation -StartupType Automatic
Start-Service FileExportStation
if ($reuse) { Remove-Item -LiteralPath $retained }
