[Setup]
AppId={{F9C215BE-8224-46C2-9EF0-59FCC91F0CAE}
AppName=文件外发专用盘配置
AppVersion=1.0
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CreateAppDir=no
Uninstallable=no
DisableProgramGroupPage=yes
OutputDir={#OutputFolder}
OutputBaseFilename=FileExport-USB-Protection
Compression=lzma2
SetupLogging=yes

[Messages]
ButtonInstall=启用管控(&I)
ButtonFinish=完成(&F)

[Files]
Source: "Enable-FileExportUsbProtection.ps1"; DestDir: "{tmp}"; Flags: deleteafterinstall
Source: "PrivateUsbDeviceProvisioning.cs"; DestDir: "{tmp}"; Flags: deleteafterinstall

[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if MsgBox('只在专用输出机上执行。请先确认 U 盘已使用微软 WinUSB。继续后，这台机器的普通 USB 存储将在重启后停用。', mbConfirmation, MB_OKCANCEL) <> IDOK then
    Result := '已取消配置。';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code, Index: Integer;
  Args, Detail: String;
  Captured: TExecOutput;
begin
  if CurStep <> ssPostInstall then Exit;
  Args := '-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "' +
    ExpandConstant('{tmp}\Enable-FileExportUsbProtection.ps1') + '" -Apply';
  if not ExecAndCaptureOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    Args, ExpandConstant('{tmp}'), SW_SHOWNORMAL, ewWaitUntilTerminated, Code, Captured) then
    RaiseException('无法启动配置程序：' + SysErrorMessage(Code));
  Detail := '';
  for Index := 0 to GetArrayLength(Captured.StdOut) - 1 do begin
    Log(Captured.StdOut[Index]);
    if Pos('USB_SETUP_FAILED: ', Captured.StdOut[Index]) = 1 then
      Detail := Copy(Captured.StdOut[Index], 19, 500);
  end;
  for Index := 0 to GetArrayLength(Captured.StdErr) - 1 do begin
    Log(Captured.StdErr[Index]);
    if Detail = '' then Detail := Copy(Captured.StdErr[Index], 1, 500);
  end;
  if Code <> 0 then RaiseException(Detail + #13#10 + '日志：' + ExpandConstant('{log}'));
  MsgBox('配置已保存。请重启输出机，然后在输出端点击「绑定介质」。', mbInformation, MB_OK);
end;
