#requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'
$writer = [IO.StreamWriter]::new([Console]::OpenStandardError(), [Text.UTF8Encoding]::new($false))
$writer.AutoFlush = $true
trap { $writer.WriteLine($_.Exception.GetBaseException().Message); exit 1 }

# 仅处理已手动移除服务程序的统一客户端。服务端和单机版使用相同 AppId。
$subkey = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{71803F8E-48B3-48C4-AC3A-4591BD162050}_is1'
$entry = Get-ItemProperty -LiteralPath "HKLM:\$subkey"
$app = $entry.InstallLocation
if (!$app -or $entry.DisplayName -notlike '*文件外发*统一客户端*') {
    throw '未找到统一客户端的安装记录。'
}
$root = Join-Path $env:ProgramData 'FileExportVM'
$data = Join-Path $root 'station'
$settings = Join-Path $app 'station\appsettings.json'
$retained = Join-Path $root 'retained-station.json'
$exe = Join-Path $app 'station\StationService.exe'
if ((Test-Path -LiteralPath $exe) -or (Test-Path -LiteralPath (Join-Path $app 'server\Server.exe')) -or
    (Test-Path -LiteralPath (Join-Path $root 'api.json')) -or (Test-Path -LiteralPath (Join-Path $root 'postgres')) -or
    (Get-Service -Name FileExportApi,FileExportScan,FileExportVM-PostgreSQL -ErrorAction SilentlyContinue)) {
    throw '本机仍有服务程序或服务器数据，不适用残留登记修复。'
}
foreach ($path in @($root,$data,$retained,$settings)) {
    if ((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "路径存在重定向：$path"
    }
}
if (Test-Path -LiteralPath (Join-Path $data 'operation.json')) {
    throw '存在未完成的输出任务，已停止修复并保留原记录。'
}
$services = @(Get-CimInstance Win32_Service -Filter "Name='FileExportStation' OR Name='FileExportUsbProvisioner'")
foreach ($service in $services) {
    if ($service.PathName -notmatch ('^"?'+[regex]::Escape($exe)+'"?( --usb-provisioner)?$')) {
        throw "服务路径与安装记录不一致：$($service.Name)"
    }
    if ($service.State -ne 'Stopped') { throw '客户端服务仍在运行，请重启此电脑后再修复。' }
}
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$reg = Join-Path ([Environment]::SystemDirectory) 'reg.exe'
& $reg copy "HKLM\$subkey" "HKLM\SOFTWARE\FileExportRepair\$stamp" /s | Out-Null
if ($LASTEXITCODE) { throw '无法备份旧安装记录。' }
foreach ($service in $services) {
    & "$env:SystemRoot\System32\sc.exe" delete $service.Name | Out-Null
    if ($LASTEXITCODE -notin @(0,1060,1072)) { throw "无法注销残留服务：$($service.Name)" }
}
# 有原配置时按保留数据重装处理。只剩数据目录时将其原地归档，不删除文件。
if ((Test-Path -LiteralPath $settings) -and !(Test-Path -LiteralPath $retained) -and (Test-Path -LiteralPath $root)) {
    $config = Get-Content -Raw -LiteralPath $settings -Encoding UTF8 | ConvertFrom-Json
    if ($config.StationData -eq $data -and $config.CertificateThumbprint -match '^[A-F0-9]{40}$' -and
        (Test-Path -LiteralPath ('Cert:\LocalMachine\My\' + $config.CertificateThumbprint))) {
        Copy-Item -LiteralPath $settings -Destination $retained
    }
}
if ((Test-Path -LiteralPath $data) -and !(Test-Path -LiteralPath $retained)) {
    Rename-Item -LiteralPath $data -NewName "station-backup-$stamp"
}
Remove-Item -LiteralPath "HKLM:\$subkey" -Recurse -Force
