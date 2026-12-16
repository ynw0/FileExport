$ErrorActionPreference='Stop'
$script=Join-Path $PSScriptRoot '../../deploy/windows/Uninstall-FileExport.ps1'
$errors=$null;$tokens=$null
[System.Management.Automation.Language.Parser]::ParseFile($script,[ref]$tokens,[ref]$errors)|Out-Null
if ($errors.Count) { throw ($errors|Out-String) }
# GitHub hosted disposable Windows VM: test product-specific files and
# confirm an unrelated directory is untouched. No real database or USB changes.
$app=Join-Path $env:RUNNER_TEMP 'FileExport-uninstall-test'
$unrelated=Join-Path $app 'unrelated'
$dirs=@((Join-Path $app 'desktop'),(Join-Path $app 'upgrade-history'),$unrelated,
    (Join-Path $env:ProgramData 'FileExportVM'),(Join-Path $env:ProgramData 'FileExportDiagnostics'),
    (Join-Path $env:LOCALAPPDATA 'FileExport'))
foreach ($dir in $dirs) {
    if(Test-Path -LiteralPath $dir){throw "Fixture path already exists: $dir"}
    New-Item -ItemType Directory -Path $dir -Force|Out-Null
    Set-Content -LiteralPath (Join-Path $dir 'fixture.txt') -Value 'fixture'
}
$copy=Join-Path $env:RUNNER_TEMP 'FileExport-uninstall-test.ps1'
Get-Content -LiteralPath $script -Raw -Encoding UTF8 | Set-Content -LiteralPath $copy -Encoding utf8BOM
& powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $copy -AppDir $app
if($LASTEXITCODE -ne 0){throw "Uninstall fixture failed: $LASTEXITCODE"}
foreach($dir in $dirs|Where-Object{$_ -ne $unrelated}){
    if(Test-Path -LiteralPath $dir){throw "Uninstall left $dir"}
}
if(!(Test-Path -LiteralPath (Join-Path $unrelated 'fixture.txt'))){throw 'Unrelated data was deleted'}
Remove-Item -LiteralPath $app -Recurse -Force
Remove-Item -LiteralPath $copy -Force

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
$runtime=Join-Path $testInstall 'desktop\runtime-created.txt';Set-Content -LiteralPath $runtime -Value 'fixture'
$remove=Start-Process -FilePath $uninstaller.FullName -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART') -Wait -PassThru
if($remove.ExitCode -ne 0){throw "Office uninstall failed: $($remove.ExitCode)"}
if(Test-Path -LiteralPath $runtime){throw 'Uninstall left generated files'}
if(Test-Path -LiteralPath (Join-Path $testInstall 'tools')){throw 'Uninstall left tools'}
if(Test-Path -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{71803F8E-48B3-48C4-AC3A-4591BD162050}_is1'){throw 'Uninstall registration left behind'}

