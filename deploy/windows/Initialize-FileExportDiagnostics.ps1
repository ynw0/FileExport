[CmdletBinding()]
param([switch] $Services)
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:ProgramData 'FileExportDiagnostics'
$admin = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
$system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
$trusted = @($admin.Value,$system.Value)
function Protect-DiagnosticDirectory {
    param([string] $Path,[string] $Service)
    if (Test-Path -LiteralPath $Path) {
        $item = Get-Item -LiteralPath $Path -Force
        $acl = Get-Acl -LiteralPath $Path
        if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $trusted) {
            throw '诊断日志目录不是受信任的本地目录。'
        }
        # Refuse to trust a preexisting path that an ordinary user can modify.
        $allow = @($trusted)
        if ($Service) { $allow += [Security.Principal.NTAccount]::new($Service).Translate([Security.Principal.SecurityIdentifier]).Value }
        foreach ($rule in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])) {
            if ($rule.AccessControlType -eq 'Allow' -and $rule.IdentityReference.Value -notin $allow -and
                ($rule.FileSystemRights -band [Security.AccessControl.FileSystemRights]::WriteData)) {
                throw '诊断日志目录可被非授权账号写入。'
            }
        }
    } else { New-Item -ItemType Directory -Path $Path | Out-Null }
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetOwner($admin)
    $acl.SetAccessRuleProtection($true,$false)
    foreach ($sid in @($admin,$system)) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    }
    if ($Service) {
        $sid = [Security.Principal.NTAccount]::new($Service)
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'Modify','ContainerInherit,ObjectInherit','None','Allow'))
    }
    Set-Acl -LiteralPath $Path -AclObject $acl
}
Protect-DiagnosticDirectory $root
Protect-DiagnosticDirectory (Join-Path $root 'Installer')
Protect-DiagnosticDirectory (Join-Path $root 'UsbProvisioner')
if ($Services) {
    foreach ($name in @('Api','Scan','Station')) {
        if (!(Get-Service -Name "FileExport$name" -ErrorAction SilentlyContinue)) { continue }
        $account = "NT SERVICE\FileExport$name"
        Protect-DiagnosticDirectory (Join-Path $root $name) $account
    }
}
