[Setup]
AppName=文件外发管控 · 统一客户端重装修复
AppVersion=1.0
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CreateAppDir=no
Uninstallable=no
DisableProgramGroupPage=yes
OutputDir={#OutputFolder}
OutputBaseFilename=FileExport-Client-Repair
CloseApplications=no
SetupLogging=yes

[Messages]
ButtonInstall=修复(&I)
ButtonFinish=完成(&F)
ReadyLabel1=将备份并清理已手动删除的统一客户端安装记录和已停止的残留服务，保留本地数据。

[Files]
Source: "Repair-FileExportClient.ps1"; DestDir: "{tmp}"; Flags: deleteafterinstall

[Code]
procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
  Captured: TExecOutput;
  Detail: String;
begin
  if CurStep <> ssPostInstall then Exit;
  if not ExecAndCaptureOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "' + ExpandConstant('{tmp}\Repair-FileExportClient.ps1') + '"',
    ExpandConstant('{tmp}'), SW_HIDE, ewWaitUntilTerminated, Code, Captured) then
    RaiseException(SysErrorMessage(Code));
  if Code <> 0 then begin
    Detail := '请查看安装日志。';
    if GetArrayLength(Captured.StdErr) > 0 then Detail := Captured.StdErr[0];
    RaiseException('修复未完成。' + Detail);
  end;
  MsgBox('旧安装记录已清理。请重启此电脑，然后运行从服务网页下载的统一客户端安装包。', mbInformation, MB_OK);
end;
