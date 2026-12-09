@echo off
setlocal
set "FILEEXPORT_DIAG=%TEMP%\FileExport-VM-check-%RANDOM%.txt"
(
    echo === FileExport Windows services ===
    "%SystemRoot%\System32\sc.exe" query FileExportApi
    "%SystemRoot%\System32\sc.exe" query FileExportScan
    "%SystemRoot%\System32\sc.exe" query FileExportStation
    "%SystemRoot%\System32\sc.exe" query FileExportVM-PostgreSQL
    echo.
    echo === Direct HTTPS probe, with certificate validation ===
    "%SystemRoot%\System32\curl.exe" --noproxy "*" --connect-timeout 3 --max-time 8 --silent --show-error --include "https://localhost:7443/health/ready"
    echo.
    echo === Windows PowerShell HTTPS probe, no proxy ===
    "%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -Command "[Net.ServicePointManager]::SecurityProtocol=[Net.SecurityProtocolType]::Tls12; $request=[Net.HttpWebRequest]::CreateHttp('https://localhost:7443/health/ready'); $request.Proxy=$null; $request.Timeout=5000; $request.AllowAutoRedirect=$false; try { $reply=$request.GetResponse(); try { 'HTTP ' + [int]$reply.StatusCode } finally { $reply.Dispose() } } catch { $problem=$_.Exception; while ($problem) { $problem.Message; $problem=$problem.InnerException } }"
    echo.
    echo === Relevant Windows warnings and errors ===
    "%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -Command "$events=Get-WinEvent -FilterHashtable @{LogName=@('Application','System');StartTime=(Get-Date).AddHours(-24);Level=@(1,2,3)} -MaxEvents 400 -ErrorAction SilentlyContinue; $selected=$events | Where-Object { $_.ProviderName -match 'FileExport' -or $_.Message -match 'FileExportApi|FileExportScan|FileExportStation|FileExportVM-PostgreSQL|Server\.exe' } | Select-Object -First 14; if (!$selected) { 'No matching Windows events found.' }; foreach ($item in $selected) { '{0:yyyy-MM-dd HH:mm:ss} {1} [{2}]' -f $item.TimeCreated,$item.ProviderName,$item.Id; $item.Message -replace '(?i)(password|pwd)(\s*[=:]\s*)[^;\s]+','$1$2[redacted]'; '' }"
) > "%FILEEXPORT_DIAG%" 2>&1
echo Report: "%FILEEXPORT_DIAG%"
start "" "%SystemRoot%\System32\notepad.exe" "%FILEEXPORT_DIAG%"
endlocal
