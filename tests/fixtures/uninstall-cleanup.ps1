$ErrorActionPreference='Stop'
$script=Join-Path $PSScriptRoot '../../deploy/windows/Uninstall-FileExport.ps1'
$errors=$null;$tokens=$null
[System.Management.Automation.Language.Parser]::ParseFile($script,[ref]$tokens,[ref]$errors)|Out-Null
if ($errors.Count) { throw ($errors|Out-String) }
# Compile the real installer definition with small payload fixtures, then
# exercise installation and the actual Inno uninstall hook without a database.
$compiler=Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'
if (!(Test-Path $compiler)) {
    choco install innosetup -y --no-progress
    if ($LASTEXITCODE -ne 0) { throw 'Inno Setup installation failed' }
}
$stageRoot=Join-Path $env:RUNNER_TEMP 'FileExport-uninstall-inno-test'
$stage=Join-Path $stageRoot 'windows'
$payload=Join-Path $stageRoot 'payload'
$dist=Join-Path $stageRoot 'dist'
New-Item -ItemType Directory -Path $stage,$dist -Force|Out-Null
$source=Join-Path $PSScriptRoot '../../deploy/windows'
foreach($name in @('FileExportSetup.iss','Install-FileExportVm.ps1','Register-FileExportService.ps1','ServiceRegistration.ps1','WindowsServerIdentity.ps1','Set-FileExportUsbPolicy.ps1','Initialize-FileExportDiagnostics.ps1','Update-FileExport.ps1','Uninstall-FileExport.ps1')){
    Get-Content -LiteralPath (Join-Path $source $name) -Raw -Encoding UTF8 | Set-Content -LiteralPath (Join-Path $stage $name) -Encoding utf8BOM
}
Set-Content -LiteralPath (Join-Path $stage 'release.json') -Value '{"version":"0.2.18","postgresql":"17.12"}' -Encoding utf8BOM
Set-Content -LiteralPath (Join-Path $stageRoot '部署与设备接入.md') -Value 'fixture'
$postgres=Join-Path $stageRoot 'postgresql.exe'; Set-Content -LiteralPath $postgres -Value 'fixture'
foreach($component in @('desktop','server','station')){
    $dir=Join-Path $payload $component; New-Item -ItemType Directory -Path $dir -Force|Out-Null
    $name=switch($component){'desktop'{'DesktopClient.exe'} 'server'{'Server.exe'} 'station'{'StationService.exe'}}
    Set-Content -LiteralPath (Join-Path $dir $name) -Value 'fixture'
}
& $compiler '/DAppVersion=0.2.18' "/DPayload=$payload" "/DPostgreSqlInstaller=$postgres" "/DOutputFolder=$dist" (Join-Path $stage 'FileExportSetup.iss')
if($LASTEXITCODE -ne 0){throw 'Uninstall test installer compile failed'}
$exe=Join-Path $dist 'FileExport-Setup-x64-0.2.18.exe'
$testInstall=Join-Path $stageRoot 'installed'
$install=Start-Process -FilePath $exe -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/TYPE=office',('/DIR="'+$testInstall+'"')) -Wait -PassThru
if($install.ExitCode -ne 0){throw "Office install failed: $($install.ExitCode)"}
$uninstaller=Get-ChildItem -LiteralPath $testInstall -Filter 'unins*.exe' | Select-Object -First 1
if(!$uninstaller){throw 'Missing uninstaller'}

# The actual registered installation is required. Verify an arbitrary target is rejected.
$helper=Join-Path $testInstall 'tools\Uninstall-FileExport.ps1'
$uninstallKey='HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{71803F8E-48B3-48C4-AC3A-4591BD162050}_is1'
$unrelated=Join-Path $testInstall 'unrelated'
$external=Join-Path $stageRoot 'external'
$fake=Join-Path $stageRoot 'wrong-install'
foreach($dir in @($unrelated,$external,(Join-Path $fake 'desktop'))){
    New-Item -ItemType Directory -Path $dir -Force|Out-Null
    Set-Content -LiteralPath (Join-Path $dir 'keep.txt') -Value 'keep'
}
function Invoke-Helper([string]$Target){
    $job=Start-Process -FilePath powershell.exe -ArgumentList @('-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',('"{0}"' -f $helper),'-AppDir',('"{0}"' -f $Target)) -Wait -PassThru
    return $job.ExitCode
}
function Assert-Exists([string]$Path){ if(!(Test-Path -LiteralPath $Path)){throw "Expected retained: $Path"} }
function Assert-Removed([string]$Path){ if(Test-Path -LiteralPath $Path){throw "Uninstall left: $Path"} }

if((Invoke-Helper $fake) -eq 0){throw 'Unregistered install was accepted'}
Assert-Exists (Join-Path $fake 'desktop\keep.txt')
$runtime=Join-Path $testInstall 'desktop\runtime-created.txt'
Set-Content -LiteralPath $runtime -Value 'fixture'
# Create an ordinary application-data tree, historical backup, and two junctions.
$vmData=Join-Path $env:ProgramData 'FileExportVM'
$diagnostics=Join-Path $env:ProgramData 'FileExportDiagnostics'
$pgHome=Join-Path $env:ProgramFiles 'FileExportVM-PostgreSQL'
$localData=Join-Path $env:LOCALAPPDATA 'FileExport'
$roamingData=Join-Path $env:APPDATA 'FileExport'
$backup=$testInstall+'.backup-20261216-123456-abcdef12'
$unrelatedBackup=$testInstall+'.backup-user'
$dirs=@($vmData,$pgHome,$localData,$roamingData,$backup,(Join-Path $testInstall 'upgrade-history'),(Join-Path $testInstall 'tools\generated'))
foreach($dir in $dirs+@($diagnostics,$unrelatedBackup)){
    New-Item -ItemType Directory -Path $dir -Force|Out-Null
    Set-Content -LiteralPath (Join-Path $dir 'fixture.txt') -Value 'fixture'
}
New-Item -ItemType Junction -Path (Join-Path $testInstall 'desktop\external-link') -Target $external|Out-Null
New-Item -ItemType Junction -Path (Join-Path $localData 'external-link') -Target $external|Out-Null

# Same service name with a different executable must not be removed or stop cleanup halfway.
if(Get-Service -Name FileExportApi -ErrorAction SilentlyContinue){throw 'unexpected existing fixture service'}
$sc=Join-Path $env:SystemRoot 'System32\sc.exe'
& $sc create FileExportApi binPath= "$env:SystemRoot\System32\cmd.exe" start= demand
if($LASTEXITCODE -ne 0){throw 'Cannot register foreign fixture service'}
if((Invoke-Helper $testInstall) -eq 0){throw 'Foreign service accepted'}
Assert-Exists $runtime
Assert-Exists $uninstallKey
if(!(Get-Service -Name FileExportApi -ErrorAction SilentlyContinue)){throw 'Foreign service was removed'}
& $sc delete FileExportApi
if($LASTEXITCODE -ne 0){throw 'Cannot clean up foreign fixture service'}

# Register an owned stopped service; exercise the actual service deletion path without starting a fake executable.
$server=Join-Path $testInstall 'server\Server.exe'
New-Item -ItemType Directory -Path (Split-Path -Parent $server) -Force|Out-Null
Set-Content -LiteralPath $server -Value 'fixture'
& $sc create FileExportApi binPath= ('"{0}" --config fixture' -f $server) start= demand
if($LASTEXITCODE -ne 0){throw 'Cannot register owned fixture service'}

# Verify certificate selection: own private CA and issued server cert are removed, unrelated localhost stays.
$ca=New-SelfSignedCertificate -Type Custom -Subject 'CN=FileExport VM Local CA' -CertStoreLocation Cert:\LocalMachine\My -KeyUsage CertSign,CRLSign -TextExtension '2.5.29.19={critical}{text}ca=1&pathlength=0'
$caFile=Join-Path $stageRoot 'ca.cer'
Export-Certificate -Cert $ca -FilePath $caFile|Out-Null
Import-Certificate -FilePath $caFile -CertStoreLocation Cert:\LocalMachine\Root|Out-Null
$ownCert=New-SelfSignedCertificate -DnsName localhost -Signer $ca -CertStoreLocation Cert:\LocalMachine\My
$foreignCert=New-SelfSignedCertificate -DnsName localhost -CertStoreLocation Cert:\LocalMachine\My
$caMy='Cert:\LocalMachine\My\'+$ca.Thumbprint
$caRoot='Cert:\LocalMachine\Root\'+$ca.Thumbprint
$ownPath='Cert:\LocalMachine\My\'+$ownCert.Thumbprint
$foreignPath='Cert:\LocalMachine\My\'+$foreignCert.Thumbprint

# Actual Inno uninstall must remove product data and leave unrelated paths/certs untouched.
$remove=Start-Process -FilePath $uninstaller.FullName -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART') -Wait -PassThru
if($remove.ExitCode -notin @(0,3010)){throw "Office uninstall failed: $($remove.ExitCode)"}
foreach($path in $dirs+@($diagnostics,$runtime,$server,$helper,(Join-Path $testInstall 'tools'),$uninstallKey,$caMy,$caRoot,$ownPath)){
    Assert-Removed $path
}
if(Get-Service -Name FileExportApi -ErrorAction SilentlyContinue){throw 'Owned service was not removed'}
foreach($path in @((Join-Path $unrelated 'keep.txt'),(Join-Path $external 'keep.txt'),(Join-Path $unrelatedBackup 'fixture.txt'),$foreignPath)){Assert-Exists $path}
Remove-Item -LiteralPath $foreignPath -DeleteKey -Force
Write-Host 'PASS: registered-path guard, service ownership, full Inno uninstall, private certificates, junction isolation, backups and user data.'
