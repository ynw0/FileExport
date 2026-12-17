#ifndef AppVersion
  #define AppVersion "0.2.18"
#endif
[Setup]
AppId={{71803F8E-48B3-48C4-AC3A-4591BD162050}
AppName=文件外发管控
AppVersion={#AppVersion}
DefaultDirName={autopf}\FileExport
DefaultGroupName=文件外发管控
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
OutputDir={#OutputFolder}
OutputBaseFilename=FileExport-Setup-x64-{#AppVersion}
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
SetupLogging=yes
UninstallLogging=no
CloseApplications=yes
CloseApplicationsFilter=DesktopClient.exe
VersionInfoVersion={#AppVersion}

[Languages]
Name: "default"; MessagesFile: "compiler:Default.isl"

[Messages]
ButtonNext=下一步(&N)
ButtonBack=上一步(&B)
ButtonInstall=安装(&I)
ButtonFinish=完成(&F)
ButtonCancel=取消
WizardSelectComponents=选择安装内容
WizardInstalling=正在安装文件外发管控
WizardReady=准备安装

[Types]
Name: "vm"; Description: "单台虚拟机验收（服务端、申请端、输出端）"
Name: "office"; Description: "仅安装申请客户端"

[Components]
Name: "desktop"; Description: "申请客户端"; Types: vm office; Flags: fixed
Name: "vm"; Description: "本地服务端、数据库与输出端"; Types: vm

[Files]
Source: "Update-FileExport.ps1"; DestDir: "{tmp}"; Flags: deleteafterinstall
Source: "Uninstall-FileExport.ps1"; DestDir: "{code:InstallRoot}\tools"; Flags: ignoreversion
Source: "release.json"; DestDir: "{code:InstallRoot}"; Flags: ignoreversion
Source: "Initialize-FileExportDiagnostics.ps1"; DestDir: "{code:InstallRoot}\tools"; Flags: ignoreversion; Components: vm
Source: "{#Payload}\desktop\*"; DestDir: "{code:InstallRoot}\desktop"; Flags: ignoreversion recursesubdirs createallsubdirs; Components: desktop
Source: "{#Payload}\server\*"; DestDir: "{code:InstallRoot}\server"; Flags: ignoreversion recursesubdirs createallsubdirs; Components: vm
Source: "{#Payload}\station\*"; DestDir: "{code:InstallRoot}\station"; Flags: ignoreversion recursesubdirs createallsubdirs; Components: vm
Source: "Install-FileExportVm.ps1"; DestDir: "{code:InstallRoot}\tools"; Flags: ignoreversion; Components: vm
Source: "Register-FileExportService.ps1"; DestDir: "{code:InstallRoot}\tools"; Flags: ignoreversion; Components: vm
Source: "ServiceRegistration.ps1"; DestDir: "{code:InstallRoot}\tools"; Flags: ignoreversion; Components: vm
Source: "WindowsServerIdentity.ps1"; DestDir: "{code:InstallRoot}\tools"; Flags: ignoreversion; Components: vm
Source: "Set-FileExportUsbPolicy.ps1"; DestDir: "{code:InstallRoot}\tools"; Flags: ignoreversion; Components: vm
Source: "{#PostgreSqlInstaller}"; DestDir: "{code:InstallRoot}\tools"; DestName: "postgresql-installer.exe"; Flags: ignoreversion; Components: vm
Source: "..\部署与设备接入.md"; DestDir: "{code:InstallRoot}"; Flags: ignoreversion

[Icons]
Name: "{group}\服务端管理网页"; Filename: "https://localhost:7443/"; Components: vm
Name: "{group}\诊断日志（管理员）"; Filename: "{commonappdata}\FileExportDiagnostics"
Name: "{group}\文件外发申请和审批"; Filename: "{app}\desktop\DesktopClient.exe"; Parameters: "{code:ServerAddress}"; Components: desktop
Name: "{group}\文件外发输出端"; Filename: "{app}\desktop\DesktopClient.exe"; Parameters: "https://localhost:7443/ --station"; Components: vm
Name: "{group}\单机验收账号"; Filename: "{commonappdata}\FileExportVM\Accounts.txt"; Components: vm

[UninstallDelete]
Type: files; Name: "{app}\tools\Uninstall-FileExport.ps1"
Type: dirifempty; Name: "{app}\tools"
Type: dirifempty; Name: "{app}"

[Code]
var
  OptionsPage: TInputQueryWizardPage;
  Upgrading: Boolean;
  PreviousVersion: String;
  CleanupNeedsRestart: Boolean;

function InstallRoot(Param: String): String;
begin
  if Upgrading then Result := ExpandConstant('{tmp}\next')
  else Result := ExpandConstant('{app}');
end;

procedure SaveLifecycleLog(Prefix: String);
var Source, Destination: String;
begin
  Source := ExpandConstant('{log}');
  if (Source = '') or not FileExists(Source) then Exit;
  if Pos('Setup Log ', ExtractFileName(Source)) = 1 then
    RegWriteStringValue(HKLM64, 'SOFTWARE\FileExport\SetupLogs', Source, '');
  Destination := ExpandConstant('{commonappdata}\FileExportDiagnostics\Installer\') + Prefix + '-' + ExtractFileName(Source);
  if not FileCopy(Source, Destination, True) then Log('Could not preserve log at ' + Destination);
end;

procedure DeinitializeSetup;
begin
  SaveLifecycleLog('install');
end;

procedure InitializeWizard;
begin
  OptionsPage := CreateInputQueryPage(wpSelectComponents, '连接设置', '配置申请端地址',
    '请填写业务服务器的 HTTPS 地址。');
  OptionsPage.Add('已有服务器 HTTPS 地址：', False);
  OptionsPage.Values[0] := GetPreviousData('ServerAddress', 'https://localhost:7443/');
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := (PageID = OptionsPage.ID) and WizardIsComponentSelected('vm');
end;

function ServerAddress(Param: String): String;
begin
  if WizardIsComponentSelected('vm') then Result := 'https://localhost:7443/'
  else Result := Trim(OptionsPage.Values[0]);
end;

procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
  SetPreviousData(PreviousDataKey, 'ServerAddress', ServerAddress(''));
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var Value: String;
begin
  Result := True;
  if (CurPageID = wpSelectComponents) and WizardIsComponentSelected('vm') and
     not FileExists(ExpandConstant('{app}\server\Server.exe')) then begin
    Result := MsgBox('单机测试模式将禁用本机普通 USB 存储驱动。请仅在专用测试机或虚拟机安装，确认没有正在使用的移动存储设备。是否继续？',
      mbConfirmation, MB_YESNO) = IDYES;
    Exit;
  end;
  if (CurPageID <> OptionsPage.ID) or WizardIsComponentSelected('vm') then Exit;
  Value := Trim(OptionsPage.Values[0]);
  Result := (Pos('https://', Lowercase(Value)) = 1) and (Length(Value) > 8) and
            (Pos('"', Value) = 0) and (Pos(' ', Value) = 0) and (Pos(#9, Value) = 0);
  if not Result then MsgBox('请输入有效的 HTTPS 服务器地址。', mbError, MB_OK);
end;

function SetupLogDescription: String;
var LogPath: String;
begin
  LogPath := ExpandConstant('{log}');
  if (LogPath <> '') and FileExists(LogPath) then
    Result := '安装器日志：' + LogPath
  else
    Result := '安装器日志不可用，请保留此对话框的错误详情。';
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  OldPath, Key: String;
  WasServer: Boolean;
begin
  Result := '';
  Key := 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{71803F8E-48B3-48C4-AC3A-4591BD162050}_is1';
  Upgrading := RegQueryStringValue(HKLM64, Key, 'DisplayVersion', PreviousVersion);
  if not Upgrading then Exit;
  if RegQueryStringValue(HKLM64, Key, 'InstallLocation', OldPath) and (OldPath <> '') and
     (CompareText(RemoveBackslashUnlessRoot(OldPath), ExpandConstant('{app}')) <> 0) then begin
    Result := '请使用原安装目录升级：' + OldPath;
    Exit;
  end;
  WasServer := FileExists(ExpandConstant('{app}\server\Server.exe'));
  if WasServer <> WizardIsComponentSelected('vm') then
    Result := '请选用原安装类型升级。';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code, Index: Integer;
  Args, Phase, Failure, Line: String;
  Captured: TExecOutput;
  Started: Boolean;
begin
  if CurStep <> ssPostInstall then Exit;
  if Upgrading then begin
    WizardForm.StatusLabel.Caption := '正在比较版本并更新变化的文件…';
    Args := '-NoProfile -ExecutionPolicy RemoteSigned -File "' +
      ExpandConstant('{tmp}\Update-FileExport.ps1') + '" -AppDir "' + ExpandConstant('{app}') +
      '" -Payload "' + ExpandConstant('{tmp}\next') + '" -PreviousVersion "' + PreviousVersion + '"';
    Started := ExecAndCaptureOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
      Args, ExpandConstant('{tmp}'), SW_HIDE, ewWaitUntilTerminated, Code, Captured);
    if not Started or (Code <> 0) then begin
      Failure := '';
      for Index := 0 to GetArrayLength(Captured.StdErr) - 1 do begin
        Log(Captured.StdErr[Index]);
        if Failure = '' then Failure := Captured.StdErr[Index];
      end;
      RaiseException('升级未完成。' + Failure + #13#10 + SetupLogDescription);
    end;
    Exit;
  end;
  if not WizardIsComponentSelected('vm') then Exit;
  WizardForm.StatusLabel.Caption := '正在初始化本机数据库、账号与服务，请稍候…';
  Args := '-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "' + ExpandConstant('{app}\tools\Install-FileExportVm.ps1') +
    '" -AppDir "' + ExpandConstant('{app}') + '" -PostgreSqlInstaller "' +
    ExpandConstant('{app}\tools\postgresql-installer.exe') + '"';
  Log('Launching FileExport VM configuration. The installer log exists before PowerShell starts.');
  try
    Started := ExecAndCaptureOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Args,
      ExpandConstant('{app}'), SW_SHOWNORMAL, ewWaitUntilTerminated, Code, Captured);
  except
    RaiseException('无法捕获单机配置输出。' + GetExceptionMessage + #13#10 + SetupLogDescription);
  end;
  if not Started then
    RaiseException('无法启动单机配置。' + SysErrorMessage(Code) + #13#10 + SetupLogDescription);

  Phase := '';
  Failure := '';
  for Index := 0 to GetArrayLength(Captured.StdOut) - 1 do begin
    Line := Trim(Captured.StdOut[Index]);
    if Pos('FILEEXPORT_STEP: ', Line) = 1 then begin
      Phase := Copy(Line, 18, Length(Line));
      Log(Line);
    end;
  end;
  for Index := 0 to GetArrayLength(Captured.StdErr) - 1 do begin
    Line := Trim(Captured.StdErr[Index]);
    { 脚本启动后只记录主动脱敏的错误，原生子程序输出留在受限的详细日志。 }
    if (Line <> '') and (Pos('FILEEXPORT_ERROR: ', Line) = 1) then begin
      Failure := Copy(Line, 19, 360);
      Log(Line);
    end else if (Line <> '') and (Phase = '') then begin
      Log('PowerShell startup: ' + Line);
      if Failure = '' then Failure := Copy(Line, 1, 360);
    end;
  end;
  if Captured.Error then Log('The captured process output is incomplete.');
  if Code <> 0 then begin
    if Phase = '' then Phase := 'PowerShell 启动';
    if Failure = '' then Failure := '配置程序未返回可显示的错误详情。';
    RaiseException('单机验收安装失败，阶段 ' + Phase + '，退出码 ' + IntToStr(Code) +
      '。' + #13#10 + Failure + #13#10 + SetupLogDescription);
  end;
end;

function InitializeUninstall: Boolean;
begin
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Code, Index: Integer;
  Script, Args, Failure: String;
  Captured: TExecOutput;
begin
  if CurUninstallStep <> usUninstall then Exit;
  if not UninstallSilent then begin
    if MsgBox('彻底卸载将永久删除本机 FileExport 的申请、审批、审计、文件、专用数据库、设备绑定和配置，不保留备份。是否继续？',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2) <> IDYES then Abort;
  end;
  Script := ExpandConstant('{app}\tools\Uninstall-FileExport.ps1');
  if not FileExists(Script) then begin
    Log('Missing complete uninstall helper.');
    SuppressibleMsgBox('缺少卸载清理程序，请重新安装本版本后再卸载。', mbError, MB_OK, IDOK);
    Abort;
  end;
  Args := '-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "' + Script +
    '" -AppDir "' + ExpandConstant('{app}') + '"';
  if not ExecAndCaptureOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    Args, ExpandConstant('{tmp}'), SW_HIDE, ewWaitUntilTerminated, Code, Captured) then begin
    Log('Could not start complete uninstall helper.');
    SuppressibleMsgBox('无法启动彻底卸载程序。', mbError, MB_OK, IDOK);
    Abort;
  end;
  if (Code <> 0) and (Code <> 3010) then begin
    Failure := '';
    for Index := 0 to GetArrayLength(Captured.StdErr) - 1 do begin
      Log(Captured.StdErr[Index]);
      if Failure = '' then Failure := Captured.StdErr[Index];
    end;
    if Failure = '' then Failure := '清理程序退出码：' + IntToStr(Code);
    SuppressibleMsgBox('卸载尚未完成。请处理以下问题后重新卸载：' + #13#10 + Failure, mbError, MB_OK, IDOK);
    Abort;
  end;
  CleanupNeedsRestart := Code = 3010;
end;

function UninstallNeedRestart: Boolean;
begin
  Result := CleanupNeedsRestart;
end;
