param([string]$PostgreSqlInstaller)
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
Set-Content -LiteralPath (Join-Path $stage 'release.json') -Value '{"version":"0.2.20","postgresql":"17.12"}' -Encoding utf8BOM
Set-Content -LiteralPath (Join-Path $stageRoot '部署与设备接入.md') -Value 'fixture'
$postgres=Join-Path $stageRoot 'postgresql.exe'; Set-Content -LiteralPath $postgres -Value 'fixture'
foreach($component in @('desktop','server','station')){
    $dir=Join-Path $payload $component; New-Item -ItemType Directory -Path $dir -Force|Out-Null
    $name=switch($component){'desktop'{'DesktopClient.exe'} 'server'{'Server.exe'} 'station'{'StationService.exe'}}
    Set-Content -LiteralPath (Join-Path $dir $name) -Value 'fixture'
}
foreach($bundle in @('LibreOffice','Tesseract','Poppler','Browser')){
    $dir=Join-Path $payload ('server\Tools\'+$bundle)
    New-Item -ItemType Directory -Path $dir -Force|Out-Null
    Set-Content -LiteralPath (Join-Path $dir 'fixture.txt') -Value 'fixture'
}
& $compiler '/DAppVersion=0.2.20' "/DPayload=$payload" "/DPostgreSqlInstaller=$postgres" "/DOutputFolder=$dist" (Join-Path $stage 'FileExportSetup.iss')
if($LASTEXITCODE -ne 0){throw 'Uninstall test installer compile failed'}
$exe=Join-Path $dist 'FileExport-Setup-x64-0.2.20.exe'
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
    $out=Join-Path $stageRoot 'helper-stdout.txt'
    $err=Join-Path $stageRoot 'helper-stderr.txt'
    $job=Start-Process -FilePath powershell.exe -ArgumentList @('-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',('"{0}"' -f $helper),'-AppDir',('"{0}"' -f $Target)) -Wait -PassThru -RedirectStandardOutput $out -RedirectStandardError $err
    Get-Content -LiteralPath $out,$err -Encoding utf8 | Write-Host
    return $job.ExitCode
}
function Assert-Exists([string]$Path){ if(!(Test-Path -LiteralPath $Path)){throw "Expected retained: $Path"} }
function Assert-Removed([string]$Path){ if(Test-Path -LiteralPath $Path){throw "Uninstall left: $Path"} }
function Wait-UninstallIdle {
    # Inno 会把安装或卸载程序复制到临时目录再执行。父进程退出后，临时进程可能仍占用安装目录。
    $deadline=[DateTime]::UtcNow.AddSeconds(30)
    do {
        $busy=@(Get-Process -ErrorAction SilentlyContinue | Where-Object {$_.ProcessName -like 'unins*' -or $_.ProcessName -like 'FileExport-Setup-x64-*'})
        if($busy.Count -eq 0){ return }
        $busy | ForEach-Object { $_.Dispose() }
        Start-Sleep -Milliseconds 200
    } until ([DateTime]::UtcNow -ge $deadline)
    throw 'Installer process is still running'
}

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

# 镜像里的 PostgreSQL 17 会让 EDB 安装器进入升级模式，从而忽略专用目录和服务名。
# 只移除这份预装实例，随后记录仍然存在的其他数据库服务。
function Remove-RunnerPostgreSql17 {
    $stock = Join-Path $env:ProgramFiles 'PostgreSQL\17'
    $imageService = Get-Service -Name 'postgresql-x64-17' -ErrorAction SilentlyContinue
    if ($imageService) {
        try {
            if ($imageService.Status -ne 'Stopped') {
                Stop-Service -Name 'postgresql-x64-17' -Force -ErrorAction Stop
                $imageService.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(60))
            }
        } finally { $imageService.Dispose() }
    }
    $imageUninstaller = Join-Path $stock 'uninstall-postgresql.exe'
    if (Test-Path -LiteralPath $imageUninstaller -PathType Leaf) {
        $start = [Diagnostics.ProcessStartInfo]::new()
        $start.FileName = $imageUninstaller
        $start.Arguments = '--mode unattended --unattendedmodeui none'
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $process = [Diagnostics.Process]::Start($start)
        if ($null -eq $process) { throw 'Could not start the image PostgreSQL uninstaller' }
        try { $process.WaitForExit(); $code = $process.ExitCode } finally { $process.Dispose() }
        Write-Host "Image PostgreSQL uninstaller exit code: $code"
        if ($code -notin 0,3010) { throw "Image PostgreSQL uninstall failed: $code" }
    }
    foreach ($key in @(
        'HKLM:\SOFTWARE\PostgreSQL\Installations\postgresql-x64-17',
        'HKLM:\SOFTWARE\PostgreSQL\Services\postgresql-x64-17',
        'HKLM:\SOFTWARE\WOW6432Node\PostgreSQL\Installations\postgresql-x64-17',
        'HKLM:\SOFTWARE\WOW6432Node\PostgreSQL\Services\postgresql-x64-17'
    )) {
        if (!(Test-Path -LiteralPath $key)) { continue }
        $values = Get-ItemProperty -LiteralPath $key
        $recorded = @($values.'Base Directory',$values.'Data Directory',$values.'Install Location') | Where-Object { $_ }
        $belongsToImage = (!$recorded) -or @($recorded | Where-Object { ([string]$_).TrimEnd('\') -like "$stock*" -or ([string]$_).TrimEnd('\') -ieq 'C:\PostgreSQL\17' -or ([string]$_) -like 'C:\PostgreSQL\17\*' }).Count
        if ($belongsToImage) { Remove-Item -LiteralPath $key -Recurse -Force }
    }
    $remaining = Get-Service -Name 'postgresql-x64-17' -ErrorAction SilentlyContinue
    if ($remaining) {
        $remaining.Dispose()
        & (Join-Path $env:SystemRoot 'System32\sc.exe') delete postgresql-x64-17 | Out-Null
    }
    if (Test-Path -LiteralPath $stock) { Remove-Item -LiteralPath $stock -Recurse -Force }
    if ((Test-Path -LiteralPath $stock) -or (Get-Service -Name 'postgresql-x64-17' -ErrorAction SilentlyContinue) -or (Test-Path 'HKLM:\SOFTWARE\PostgreSQL\Installations\postgresql-x64-17')) {
        throw 'The runner image PostgreSQL 17 is still registered. The EDB installer would ignore the dedicated prefix.'
    }
}

# Optional integration: install exactly the same dedicated database distribution as the VM installer,
# initialize and read a real table, then exercise its native uninstall from the Inno hook.
$otherPgServices=@()
if($PostgreSqlInstaller){
    if((Test-Path -LiteralPath $pgHome) -or (Get-Service -Name FileExportVM-PostgreSQL -ErrorAction SilentlyContinue)){
        throw 'Dedicated PostgreSQL fixture is not isolated'
    }
    Remove-RunnerPostgreSql17
    $otherPgServices=@(Get-Service | Where-Object {$_.Name -match 'postgres' -and $_.Name -ne 'FileExportVM-PostgreSQL'} | Select-Object -ExpandProperty Name)
    if(Get-NetTCPConnection -State Listen -LocalPort 55432 -ErrorAction SilentlyContinue){throw 'Fixture port is occupied'}
    $secret=[Guid]::NewGuid().ToString('N')
    $options=Join-Path $stageRoot 'postgres-options.txt'
    [IO.File]::WriteAllLines($options,[string[]]@(
        "prefix=$pgHome"
        "datadir=$(Join-Path $vmData 'postgres')"
        'serverport=55432'
        'servicename=FileExportVM-PostgreSQL'
        'superaccount=postgres'
        "superpassword=$secret"
        'serviceaccount=NT AUTHORITY\NetworkService'
        'enable_acledit=1'
        'disable-components=pgAdmin,stackbuilder'
        'create_shortcuts=0'
    ),[Text.UTF8Encoding]::new($false))
    try{
        $pgTrace=Join-Path $stageRoot 'postgres-install-trace.txt'
        # 与 Install-FileExportVm.ps1 相同：整段命令行交给进程，避免 PowerShell 7 把选项文件路径再加一层引号。
        $pgArguments="--mode unattended --unattendedmodeui none --optionfile `"$options`" --debugtrace `"$pgTrace`""
        Write-Host "PostgreSQL installer arguments: $pgArguments"
        $pgStart=[Diagnostics.ProcessStartInfo]::new()
        $pgStart.FileName=$PostgreSqlInstaller
        $pgStart.Arguments=$pgArguments
        $pgStart.UseShellExecute=$false
        $pgStart.CreateNoWindow=$true
        $pgInstall=[Diagnostics.Process]::Start($pgStart)
        if($null -eq $pgInstall){throw 'Dedicated PostgreSQL installer did not start'}
        try { $pgInstall.WaitForExit(); $pgExit=$pgInstall.ExitCode } finally { $pgInstall.Dispose() }
        if($pgExit -ne 0 -or !(Test-Path -LiteralPath (Join-Path $pgHome 'bin\psql.exe') -PathType Leaf) -or !(Get-Service -Name FileExportVM-PostgreSQL -ErrorAction SilentlyContinue)){
            Write-Host "Dedicated PostgreSQL installer exit code: $pgExit; expected location: $pgHome"
            Get-ChildItem -LiteralPath $env:ProgramFiles -Directory | Where-Object {$_.Name -match 'postgres'} | Select-Object -ExpandProperty FullName | Write-Host
            Get-Service | Where-Object {$_.Name -match 'postgres'} | Select-Object Name,Status | Out-String | Write-Host
            if(Test-Path -LiteralPath $pgTrace){
                # Do not publish the entire EDB trace, which can contain connection secrets.
                Get-Content -LiteralPath $pgTrace | Where-Object {$_ -match 'error|fail|prefix|datadir|service.?name|optionfile' -and $_ -notmatch 'password|secret|errorDump'} | ForEach-Object {$_.Replace($secret,'[redacted]')} | Select-Object -Last 25 | Write-Host
            }
            throw 'Dedicated PostgreSQL installer did not create the expected database instance.'
        }
    }finally{Remove-Item -LiteralPath $options -Force; Remove-Item -LiteralPath $pgTrace -Force -ErrorAction SilentlyContinue}
    $env:PGPASSWORD=$secret
    try{
        $psql=Join-Path $pgHome 'bin\psql.exe'
        & $psql -X -w -v ON_ERROR_STOP=1 -h 127.0.0.1 -p 55432 -U postgres -d postgres -c 'CREATE TABLE uninstall_fixture(id int); INSERT INTO uninstall_fixture VALUES (42);'
        if($LASTEXITCODE -ne 0){throw 'Dedicated PostgreSQL fixture write failed'}
        $actual=& $psql -X -w -At -h 127.0.0.1 -p 55432 -U postgres -d postgres -c 'SELECT id FROM uninstall_fixture;'
        if($LASTEXITCODE -ne 0 -or $actual -ne '42'){throw 'Dedicated PostgreSQL fixture read failed'}
    }finally{Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue}
    Write-Host 'PASS: actual EDB dedicated PostgreSQL database installed and queried.'
}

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
# 办公安装默认不带服务端。先放入服务端程序，卸载才会核对该服务是否属于本目录。
$server=Join-Path $testInstall 'server\Server.exe'
New-Item -ItemType Directory -Path (Split-Path -Parent $server) -Force|Out-Null
if(!(Test-Path -LiteralPath $server)){ Set-Content -LiteralPath $server -Value 'fixture' }
if(Get-Service -Name FileExportApi -ErrorAction SilentlyContinue){throw 'unexpected existing fixture service'}
$sc=Join-Path $env:SystemRoot 'System32\sc.exe'
& $sc create FileExportApi binPath= "$env:SystemRoot\System32\cmd.exe" start= demand
if($LASTEXITCODE -ne 0){throw 'Cannot register foreign fixture service'}
if((Invoke-Helper $testInstall) -eq 0){throw 'Foreign service accepted'}
# Confirm the actual installer aborts without removing its own registration or helper on cleanup failure.
$failureLog=Join-Path $stageRoot 'expected-uninstall-failure.log'
$failed=Start-Process -FilePath $uninstaller.FullName -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/PURGEDATA',('/LOG="'+$failureLog+'"')) -Wait -PassThru
if($failed.ExitCode -eq 0){throw 'Uninstaller reported success despite an ownership conflict'}
Assert-Exists $helper
Assert-Exists $uninstaller.FullName
Assert-Exists $runtime
Assert-Exists $uninstallKey
if(!(Get-Service -Name FileExportApi -ErrorAction SilentlyContinue)){throw 'Foreign service was removed'}
& $sc delete FileExportApi
if($LASTEXITCODE -ne 0){throw 'Cannot clean up foreign fixture service'}

# Register an owned stopped service; exercise the actual service deletion path without starting a fake executable.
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

# Exercise the saved USB driver policy restoration and retry after a failed cleanup.
# 办公安装默认不带输出服务。先放入输出服务程序，卸载才会恢复本产品改过的 USB 驱动设置。
$station=Join-Path $testInstall 'station\StationService.exe'
New-Item -ItemType Directory -Path (Split-Path -Parent $station) -Force|Out-Null
if(!(Test-Path -LiteralPath $station)){ Set-Content -LiteralPath $station -Value 'fixture' }
$usbKey='HKLM:\SOFTWARE\FileExport\UsbPolicy'
$originalStarts=@{}
foreach($driver in @('USBSTOR','UASPStor')){
    $key="HKLM:\SYSTEM\CurrentControlSet\Services\$driver"
    $originalStarts[$driver]=(Get-ItemProperty -LiteralPath $key -Name Start).Start
}
New-Item -Path $usbKey -Force | Out-Null
foreach($driver in $originalStarts.Keys){
    New-ItemProperty -LiteralPath $usbKey -Name $driver -Value $originalStarts[$driver] -PropertyType DWord -Force | Out-Null
    Set-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$driver" -Name Start -Value 4
}
try {
    $locked= [IO.File]::Open($runtime,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::None)
    try {
        if((Invoke-Helper $testInstall) -ne 1){throw 'Locked file cleanup did not report failure'}
        if (!(Select-String -LiteralPath (Join-Path $stageRoot 'helper-stdout.txt') -SimpleMatch 'runtime-created.txt' -Quiet)) {
            throw 'The locked file did not produce a retry progress event'
        }
        Assert-Exists $helper
        Assert-Exists $uninstallKey
    } finally { $locked.Dispose() }
    foreach($driver in $originalStarts.Keys){
        if((Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$driver" -Name Start).Start -ne $originalStarts[$driver]){
            throw "USB driver configuration was not restored: $driver"
        }
    }
} finally {
    foreach($driver in $originalStarts.Keys){
        Set-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$driver" -Name Start -Value $originalStarts[$driver]
    }
}
Write-Host 'PASS: USB driver policy restored; locked file failure retains uninstall entry for retry.'

# Actual Inno uninstall must remove product data and leave unrelated paths/certs untouched.
$log=Join-Path $stageRoot 'uninstall-test.log'
$locked = [IO.File]::Open($runtime,'Open','Read','None')
try {
    $remove=Start-Process -FilePath $uninstaller.FullName -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/PURGEDATA',('/LOG="'+$log+'"')) -PassThru -WindowStyle Hidden
    # 模拟短时占用，等到卸载程序开始重试后再放开文件。
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    do {
        Start-Sleep -Milliseconds 250
        $retry = (Test-Path -LiteralPath $log) -and (Select-String -LiteralPath $log -SimpleMatch 'runtime-created.txt' -Quiet)
    } until ($retry -or [DateTime]::UtcNow -ge $deadline)
} finally { $locked.Dispose() }
if (!$retry) { throw 'No lock retry reported through the Inno progress callback' }
$remove.WaitForExit()
Wait-UninstallIdle
if($remove.ExitCode -notin @(0,3010)){Get-Content -LiteralPath $log | Write-Host; throw "Office uninstall failed: $($remove.ExitCode)"}
foreach($path in $dirs+@($diagnostics,$runtime,$server,$station,$helper,(Join-Path $testInstall 'tools'),$uninstallKey,$caMy,$caRoot,$ownPath)){
    Assert-Removed $path
}
if(Get-Service -Name FileExportApi -ErrorAction SilentlyContinue){throw 'Owned service was not removed'}
foreach($path in @((Join-Path $unrelated 'keep.txt'),(Join-Path $external 'keep.txt'),(Join-Path $unrelatedBackup 'fixture.txt'),$foreignPath)){Assert-Exists $path}
Remove-Item -LiteralPath $foreignPath -DeleteKey -Force
Write-Host 'PASS: registered-path guard, service ownership, full Inno uninstall, private certificates, junction isolation, backups and user data.'

if($PostgreSqlInstaller){
    if(Get-Service -Name FileExportVM-PostgreSQL -ErrorAction SilentlyContinue){throw 'Dedicated PostgreSQL service remains'}
    foreach($name in $otherPgServices){if(!(Get-Service -Name $name -ErrorAction SilentlyContinue)){throw "Unrelated PostgreSQL service $name was removed"}}
    foreach($key in @('HKLM:\SOFTWARE\PostgreSQL\Services\FileExportVM-PostgreSQL','HKLM:\SOFTWARE\WOW6432Node\PostgreSQL\Services\FileExportVM-PostgreSQL')){Assert-Removed $key}
    Write-Host 'PASS: dedicated EDB PostgreSQL uninstaller ran; data, binaries and service are gone, other PostgreSQL services remain.'
}

# Reinstall after complete uninstall (including same directory with unrelated retained data).
$again=Start-Process -FilePath $exe -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/TYPE=office',('/DIR="'+$testInstall+'"')) -Wait -PassThru
Wait-UninstallIdle
if($again.ExitCode -ne 0){throw "Reinstall failed: $($again.ExitCode)"}
Assert-Exists (Join-Path $testInstall 'desktop\DesktopClient.exe')
Assert-Exists $uninstallKey
Assert-Exists (Join-Path $unrelated 'keep.txt')
# 以当前 Windows 卸载登记为准，不选择上次卸载留下的旧 exe。
$registeredCommand=(Get-ItemProperty -LiteralPath $uninstallKey).UninstallString
if($registeredCommand -notmatch '^"([^"]+\.exe)"(?:\s|$)'){throw "Invalid registered uninstall command: $registeredCommand"}
$againUninstaller=Get-Item -LiteralPath $Matches[1]
if($againUninstaller.DirectoryName -ine $testInstall){throw 'Registered uninstaller is outside the test installation'}
$retainedFixture=Join-Path $env:LOCALAPPDATA 'FileExport\retained.txt'
New-Item -ItemType Directory -Path (Split-Path -Parent $retainedFixture) -Force | Out-Null
Set-Content -LiteralPath $retainedFixture -Value 'retained'
$againLog=Join-Path $stageRoot 'uninstall-again.log'
$againRemove=Start-Process -FilePath $againUninstaller.FullName -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',('/LOG="'+$againLog+'"')) -Wait -PassThru
Wait-UninstallIdle
if($againRemove.ExitCode -notin @(0,3010)){
    Write-Host "Second uninstall exit: $($againRemove.ExitCode); log exists: $(Test-Path -LiteralPath $againLog)"
    if(Test-Path -LiteralPath $againLog){ Get-Content -LiteralPath $againLog -Encoding Unicode | Select-Object -Last 60 | Write-Host }
    Get-ChildItem -LiteralPath $testInstall -Force -Recurse | ForEach-Object { Write-Host $_.FullName }
    throw "Second uninstall failed: $($againRemove.ExitCode)"
}
Assert-Removed $uninstallKey
Assert-Removed (Join-Path $testInstall 'desktop')
Assert-Exists (Join-Path $unrelated 'keep.txt')
Assert-Exists $retainedFixture
Write-Host 'PASS: reinstall and repeated uninstall at the same path; default uninstall preserves user data.'
