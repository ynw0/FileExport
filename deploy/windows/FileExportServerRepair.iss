[Setup]
AppId={{F309AF10-807A-4AA5-99E1-7916A406FA1F}
AppName=文件外发服务修复
AppVersion=1.0
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CreateAppDir=no
Uninstallable=no
DisableProgramGroupPage=yes
OutputDir={#OutputFolder}
OutputBaseFilename=FileExport-Server-Repair
Compression=lzma2
SolidCompression=yes
SetupLogging=yes
CloseApplications=no

[Messages]
ButtonInstall=修复(&I)
ButtonFinish=完成(&F)

[Files]
Source: "{#PatchedAssembly}"; DestDir: "{tmp}"; DestName: "Server.dll"; Flags: deleteafterinstall
Source: "Repair-FileExportServer.ps1"; DestDir: "{tmp}"; Flags: deleteafterinstall
Source: "WindowsServerIdentity.ps1"; DestDir: "{tmp}"; Flags: deleteafterinstall

[Code]
procedure CurStepChanged(CurStep: TSetupStep);
var
  Code, Index: Integer;
  Args, Detail: String;
  Captured: TExecOutput;
begin
  if CurStep <> ssPostInstall then Exit;
  WizardForm.StatusLabel.Caption := '正在修复本机 API 服务并检查 HTTPS…';
  Args := '-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "' +
    ExpandConstant('{tmp}\Repair-FileExportServer.ps1') + '" -PatchedAssembly "' +
    ExpandConstant('{tmp}\Server.dll') + '"';
  if not ExecAndCaptureOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
     Args, ExpandConstant('{tmp}'), SW_SHOWNORMAL, ewWaitUntilTerminated, Code, Captured) then
    RaiseException('无法启动修复程序：' + SysErrorMessage(Code));

  Detail := '';
  for Index := 0 to GetArrayLength(Captured.StdOut) - 1 do begin
    Log(Captured.StdOut[Index]);
    if Pos('REPAIR_FAILED: ',Captured.StdOut[Index]) = 1 then Detail := Copy(Captured.StdOut[Index], 16, 500);
  end;
  for Index := 0 to GetArrayLength(Captured.StdErr) - 1 do begin
    Log(Captured.StdErr[Index]);
    if Detail = '' then Detail := Copy(Captured.StdErr[Index], 1, 500);
  end;
  if Code = 0 then
    MsgBox('API 已通过 HTTPS 就绪检查。可直接打开申请客户端。',mbInformation,MB_OK)
  else
    RaiseException('API 未就绪。' + #13#10 + Detail + #13#10 + '日志：' + ExpandConstant('{log}'));
end;
