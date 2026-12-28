function Initialize-SetupOutput {
    # 安装器按 UTF-8 读取重定向的标准输出和错误流。
    $encoding = [Text.UTF8Encoding]::new($false)
    $stdout = [IO.StreamWriter]::new([Console]::OpenStandardOutput(),$encoding,1024,$true)
    $stderr = [IO.StreamWriter]::new([Console]::OpenStandardError(),$encoding,1024,$true)
    $stdout.AutoFlush = $true
    $stderr.AutoFlush = $true
    [Console]::SetOut($stdout)
    [Console]::SetError($stderr)
}

function Set-SetupPhase {
    param([string] $Name)
    $script:phase = $Name
    [Console]::WriteLine("FILEEXPORT_STEP: $Name")
}

function Grant-FileExportRootRead {
    param([string] $Path, [string[]] $ServiceNames)
    # 服务启动时检查父目录所有者及 ACL。读取权限仅用于根目录自身。
    $acl = Get-Acl -LiteralPath $Path
    foreach ($name in $ServiceNames) {
        $rule = [System.Security.AccessControl.FileSystemAccessRule]::new(
            "NT SERVICE\$name",'ReadAndExecute','None','None','Allow')
        $acl.AddAccessRule($rule)
    }
    Set-Acl -LiteralPath $Path -AclObject $acl
}

# Windows PowerShell 5.1 不提供 ProcessStartInfo.ArgumentList。按 Windows 的参数规则转义，
# 防止 SCM 接收到截断的 Program Files 路径或错误的服务启动参数。
function ConvertTo-ServiceNativeArgument {
    param([AllowEmptyString()][string] $Value)

    if ($Value.Length -gt 0 -and $Value -notmatch '[\s"]') { return $Value }
    $escaped = [regex]::Replace($Value, '(\\*)"', '$1$1\"')
    $escaped = [regex]::Replace($escaped, '(\\+)$', '$1$1')
    return '"' + $escaped + '"'
}

function New-FileExportVirtualService {
    param(
        [Parameter(Mandatory)] [ValidateSet('FileExportApi','FileExportScan','FileExportStation')] [string] $Name,
        [Parameter(Mandatory)] [string] $BinaryPath
    )

    $account = "NT SERVICE\$Name"
    # sc.exe 的选项和值分别是独立参数，binary path 自身包含需要保留的引号。
    $nativeArguments = @('create',$Name,'binPath=',$BinaryPath,'start=','demand','obj=',$account)
    $processInfo = [Diagnostics.ProcessStartInfo]::new()
    $processInfo.FileName = Join-Path ([Environment]::SystemDirectory) 'sc.exe'
    $processInfo.Arguments = ($nativeArguments | ForEach-Object { ConvertTo-ServiceNativeArgument $_ }) -join ' '
    $processInfo.UseShellExecute = $false
    $processInfo.CreateNoWindow = $true
    $processInfo.RedirectStandardOutput = $true
    $processInfo.RedirectStandardError = $true
    $nativeEncoding = [Text.Encoding]::GetEncoding([Globalization.CultureInfo]::CurrentCulture.TextInfo.OEMCodePage)
    $processInfo.StandardOutputEncoding = $nativeEncoding
    $processInfo.StandardErrorEncoding = $nativeEncoding
    $registration = [Diagnostics.Process]::Start($processInfo)
    try {
        $stdout = $registration.StandardOutput.ReadToEndAsync()
        $stderr = $registration.StandardError.ReadToEndAsync()
        $registration.WaitForExit()
        if ($registration.ExitCode -ne 0) {
            $detail = ($stdout.GetAwaiter().GetResult() + ' ' + $stderr.GetAwaiter().GetResult()).Trim()
            $detail = [regex]::Replace($detail, '\s+', ' ')
            if ($detail.Length -gt 240) { $detail = $detail.Substring(0,240) }
            throw "SC_CREATE_FAILED: service=$Name; code=$($registration.ExitCode); $detail"
        }
    }
    finally { $registration.Dispose() }

    $serviceKey = "HKLM:\SYSTEM\CurrentControlSet\Services\$Name"
    $registrationInfo = Get-ItemProperty -LiteralPath $serviceKey -Name ImagePath,ObjectName
    if ($registrationInfo.ImagePath -cne $BinaryPath -or $registrationInfo.ObjectName -ine $account) {
        throw "SC_CONFIGURATION_MISMATCH: service=$Name"
    }
}
