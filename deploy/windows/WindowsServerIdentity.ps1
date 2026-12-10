# Windows 服务使用本机证书库，由安装程序授予指定服务身份读取私钥。
function Grant-FileExportCertificateKeyRead {
    param([Security.Cryptography.X509Certificates.X509Certificate2] $Certificate,[string] $ServiceAccount)
    $rsa = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($Certificate)
    try {
        if ($rsa -isnot [Security.Cryptography.RSACng] -or !$rsa.Key.IsMachineKey) {
            throw '证书没有可供 Windows 服务使用的本机 CNG RSA 私钥。'
        }

        # CNG 提供程序管理持久密钥。直接更新 Windows 密钥描述符的 DACL，不依赖密钥文件位置。
        $optionType = [Security.Cryptography.CngPropertyOptions]
        $daclInformation = 4
        $readOptions = [Enum]::ToObject($optionType,$daclInformation)
        $persist = [int][Security.Cryptography.CngPropertyOptions]::Persist
        $writeOptions = [Enum]::ToObject($optionType,($persist -bor $daclInformation))
        $propertyName = 'Security Descr'
        $original = $rsa.Key.GetProperty($propertyName,$readOptions).GetValue()
        $descriptor = [Security.AccessControl.CommonSecurityDescriptor]::new($false,$false,$original,0)
        $identity = [Security.Principal.NTAccount]::new($ServiceAccount).Translate([Security.Principal.SecurityIdentifier])
        $genericRead = [int]::MinValue
        $descriptor.DiscretionaryAcl.AddAccess('Allow',$identity,$genericRead,'None','None')
        $updated = [byte[]]::new($descriptor.BinaryLength)
        $descriptor.GetBinaryForm($updated,0)
        $rsa.Key.SetProperty([Security.Cryptography.CngProperty]::new($propertyName,$updated,$writeOptions))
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
