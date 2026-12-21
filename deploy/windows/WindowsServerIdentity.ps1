function Install-FileExportHttpsRules {
    param([string] $ServerPath)
    # 公用网络只开放直连子网，域和专用网络保留跨网段访问。
    $https = @{
        Direction = 'Inbound'; Action = 'Allow'; Protocol = 'TCP'
        LocalPort = 7443; Program = $ServerPath
    }
    if (!(Get-NetFirewallRule -Name FileExportHttps -ErrorAction SilentlyContinue)) {
        New-NetFirewallRule @https -Name FileExportHttps -DisplayName 'FileExport HTTPS' -Profile Domain,Private | Out-Null
    }
    if (!(Get-NetFirewallRule -Name FileExportHttpsLocal -ErrorAction SilentlyContinue)) {
        New-NetFirewallRule @https -Name FileExportHttpsLocal -DisplayName 'FileExport HTTPS (Local subnet)' -Profile Public -RemoteAddress LocalSubnet | Out-Null
    }
}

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

function New-FileExportHttpsCertificate {
    param([Parameter(Mandatory)]$Authority)
    # DNS 名与 IP 地址必须分别使用对应的 SAN 类型。
    $names = @('localhost', $env:COMPUTERNAME)
    $domain = [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().DomainName
    if ($domain) { $names += "$env:COMPUTERNAME.$domain" }
    $san = @($names | Select-Object -Unique | ForEach-Object { "DNS=$_" })
    $addresses = foreach ($nic in [Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()) {
        if ($nic.OperationalStatus -ne 'Up') { continue }
        foreach ($entry in $nic.GetIPProperties().UnicastAddresses) {
            if (!$entry.Address.IsIPv6LinkLocal) { $entry.Address.ToString() }
        }
    }
    $san += @($addresses | Sort-Object -Unique | ForEach-Object { "IPAddress=$_" })
    $expires = (Get-Date).AddYears(1)
    if ($Authority.NotAfter -lt $expires) { $expires = $Authority.NotAfter }
    New-SelfSignedCertificate -Type Custom -Subject 'CN=localhost' -Signer $Authority -CertStoreLocation 'Cert:\LocalMachine\My' -Provider 'Microsoft Software Key Storage Provider' -KeyAlgorithm RSA -KeyLength 2048 -KeyExportPolicy NonExportable -KeyUsage DigitalSignature,KeyEncipherment -TextExtension @(
        ('2.5.29.17={text}' + ($san -join '&')),
        '2.5.29.37={text}1.3.6.1.5.5.7.3.1'
    ) -NotAfter $expires
}

function Update-FileExportHttpsCertificate {
    param([Parameter(Mandatory)][string]$Root)
    $path = Join-Path $Root 'api.json'
    $config = Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json
    if (!$config.StationEnrollment) { return }
    $public = [Security.Cryptography.X509Certificates.X509Certificate2]::new((Join-Path $Root 'vm-ca.cer'))
    try { $authority = Get-Item -LiteralPath ('Cert:\LocalMachine\My\' + $public.Thumbprint) }
    finally { $public.Dispose() }
    $cert = New-FileExportHttpsCertificate -Authority $authority
    Grant-FileExportCertificateKeyRead $cert 'NT SERVICE\FileExportApi'
    $config.WindowsHttpsCertificateThumbprint = $cert.Thumbprint
    $tempConfig = $path + '.new'
    $config | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $tempConfig -Encoding UTF8
    [IO.File]::Replace($tempConfig, $path, ($path + '.previous'))
}

function Initialize-FileExportEventLog {
    foreach ($source in @('FileExport-Api','FileExport-Scan')) {
        $logName = [Diagnostics.EventLog]::LogNameFromSourceName($source,'.')
        if (!$logName) { New-EventLog -LogName Application -Source $source }
        elseif ($logName -ine 'Application') { throw "Windows 事件源 $source 已被 $logName 使用。" }
    }
}
