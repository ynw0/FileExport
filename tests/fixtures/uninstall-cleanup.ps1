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
Get-Content -LiteralPath $script -Raw -Encoding UTF8 | Set-Content -LiteralPath $copy -Encoding UTF8
& powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $copy -AppDir $app
if($LASTEXITCODE -ne 0){throw "Uninstall fixture failed: $LASTEXITCODE"}
foreach($dir in $dirs|Where-Object{$_ -ne $unrelated}){
    if(Test-Path -LiteralPath $dir){throw "Uninstall left $dir"}
}
if(!(Test-Path -LiteralPath (Join-Path $unrelated 'fixture.txt'))){throw 'Unrelated data was deleted'}
Remove-Item -LiteralPath $app -Recurse -Force
Remove-Item -LiteralPath $copy -Force
