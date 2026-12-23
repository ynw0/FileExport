[Setup]
AppName=文件外发管控 · 统一客户端卸载修复
AppVersion=1.1
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CreateAppDir=no
Uninstallable=no
DisableProgramGroupPage=yes
OutputDir={#OutputFolder}
OutputBaseFilename=FileExport-Uninstall-Repair
SetupLogging=yes
CloseApplications=no

[Messages]
ButtonInstall=修复(&I)
ButtonFinish=完成(&F)
ReadyLabel1=请先拔下专用 U 盘。将更新本机统一客户端的卸载脚本。修复后可打开原卸载程序，选择保留数据或彻底删除。

[Files]
Source: "Uninstall-FileExport.ps1"; DestDir: "{code:ToolsPath}"; Flags: ignoreversion

[Code]
var
  Root, Uninstaller: String;

function ToolsPath(Param: String): String;
begin
  Result := AddBackslash(Root) + 'tools';
end;

function InitializeSetup: Boolean;
var
  Key, Name, Command: String;
begin
  Key := 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{71803F8E-48B3-48C4-AC3A-4591BD162050}_is1';
  Result := RegQueryStringValue(HKLM64, Key, 'DisplayName', Name) and
    (Pos('统一客户端', Name) > 0) and
    RegQueryStringValue(HKLM64, Key, 'InstallLocation', Root) and (Root <> '') and
    RegQueryStringValue(HKLM64, Key, 'UninstallString', Command);
  if Result then begin
    Uninstaller := RemoveQuotes(Command);
    Result := (CompareText(ExtractFileDir(Uninstaller), RemoveBackslashUnlessRoot(Root)) = 0) and
      FileExists(Uninstaller) and FileExists(ChangeFileExt(Uninstaller, '.dat')) and
      FileExists(ToolsPath('') + '\Uninstall-FileExport.ps1') and
      not FileExists(AddBackslash(Root) + 'server\Server.exe');
  end;
  if not Result then
    MsgBox('未找到可修复的统一客户端卸载程序，请核对安装类型和安装目录。', mbError, MB_OK);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
  LogPath: String;
begin
  if CurStep <> ssPostInstall then Exit;
  if MsgBox('卸载脚本已更新。现在打开原卸载向导？', mbConfirmation, MB_YESNO) <> IDYES then Exit;
  { 旧卸载器未显示脚本的错误文本，保留本次完整日志。 }
  LogPath := ExpandConstant('{tmp}\FileExport-Uninstall.log');
  if not Exec(Uninstaller, '/LOG="' + LogPath + '"', ExpandConstant('{tmp}'), SW_SHOWNORMAL,
              ewWaitUntilTerminated, Code) then
    RaiseException('无法启动卸载程序。' + SysErrorMessage(Code));
  if Code <> 0 then begin
    if FileCopy(LogPath, ExpandConstant('{userappdata}\FileExport-Uninstall.log'), False) then
      MsgBox('若卸载报错，请查看日志：' + ExpandConstant('{userappdata}\FileExport-Uninstall.log'), mbInformation, MB_OK);
  end;
end;
