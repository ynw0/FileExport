# Windows 服务使用本机证书库，由安装程序授予指定服务身份读取私钥。
function Grant-FileExportCertificateKeyRead {
    param([Security.Cryptography.X509Certificates.X509Certificate2] $Certificate,[string] $ServiceAccount)
    $rsa = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($Certificate)
    try {
        if ($rsa -is [Security.Cryptography.RSACng] -and $rsa.Key.IsMachineKey) {
            $path = Join-Path (Join-Path $env:ProgramData 'Microsoft\Crypto\Keys') $rsa.Key.UniqueName
        }
        elseif ($rsa -is [Security.Cryptography.RSACryptoServiceProvider] -and $rsa.CspKeyContainerInfo.MachineKeyStore) {
            $path = Join-Path (Join-Path $env:ProgramData 'Microsoft\Crypto\RSA\MachineKeys') $rsa.CspKeyContainerInfo.UniqueKeyContainerName
        }
        else { throw '证书没有可供 Windows 服务使用的本机 RSA 私钥。' }

        $access = Get-Acl -LiteralPath $path
        $principal = [Security.Principal.NTAccount]::new($ServiceAccount)
        $rule = [Security.AccessControl.FileSystemAccessRule]::new($principal,'Read','Allow')
        $access.AddAccessRule($rule)
        Set-Acl -LiteralPath $path -AclObject $access
    }
    finally { if ($rsa) { $rsa.Dispose() } }
}

function Initialize-FileExportEventLog {
    foreach ($source in @('FileExport-Api','FileExport-Scan')) {
        $logName = [Diagnostics.EventLog]::LogNameFromSourceName($source,'.')
        if (!$logName) { New-EventLog -LogName Application -Source $source }
        elseif ($logName -ine 'Application') { throw "Windows 事件源 $source 已被 $logName 使用。" }
    }
}
