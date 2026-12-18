param([Parameter(Mandatory)][string]$Installer)
$ErrorActionPreference = 'Stop'
$stream = [IO.File]::Open($Installer, 'Open', 'Read', 'ReadWrite')
try {
    $null = $stream.Seek(-12, [IO.SeekOrigin]::End)
    $reader = [IO.BinaryReader]::new($stream)
    $length = $reader.ReadInt32()
    if ([Text.Encoding]::ASCII.GetString($reader.ReadBytes(8)) -cne 'FXSITE01') { exit 0 }
    if ($length -lt 1 -or $length -gt 65536) { throw '站点配置长度无效。' }
    $null = $stream.Seek(-12 - $length, [IO.SeekOrigin]::End)
    $bytes = $reader.ReadBytes($length)
    $site = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
    $url = [uri]$site.Address
    if (!$url.IsAbsoluteUri -or $url.Scheme -ne 'https' -or $url.UserInfo -or
        $url.PathAndQuery -ne '/' -or $url.Fragment -or !$site.Root) { throw '站点配置无效。' }
    [IO.File]::WriteAllBytes((Join-Path $PSScriptRoot 'client-site.json'), $bytes)
    [Console]::WriteLine($url.AbsoluteUri)
} finally { $stream.Dispose() }
