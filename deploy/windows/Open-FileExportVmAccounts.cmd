@echo off
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -Command "Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') -Verb RunAs -ArgumentList '-NoProfile -NoExit -Command Get-Content -LiteralPath (Join-Path $env:ProgramData ''FileExportVM\Accounts.txt'')'"
