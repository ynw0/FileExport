#ifndef AppVersion
  #define AppVersion "0.2.30"
#endif
#ifndef Edition
  #define Edition "VM"
#endif
[Setup]
#if Edition == "Office" || Edition == "VM"
ChangesAssociations=yes
#endif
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
#if Edition == "VM"
OutputBaseFilename=FileExport-Setup-x64-{#AppVersion}
#else
OutputBaseFilename=FileExport-{#Edition}-x64-{#AppVersion}
#endif
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
SetupLogging=yes
UninstallLogging=no
Uninstallable=yes
CreateUninstallRegKey=yes
#if Edition == "Client"
  #define InstallLabel "统一客户端"
#elif Edition == "Office"
  #define InstallLabel "办公端"
#elif Edition == "Output"
  #define InstallLabel "输出端"
#elif Edition == "Server"
  #define InstallLabel "服务端"
#else
  #define InstallLabel "单机验收版"
#endif
UninstallDisplayName=文件外发管控系统 · {#InstallLabel} (FileExport)
#if Edition == "Server"
UninstallDisplayIcon={app}\server\Server.exe
#elif Edition == "Output"
UninstallDisplayIcon={app}\desktop\output.ico
#else
UninstallDisplayIcon={app}\desktop\DesktopClient.exe
#endif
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

#if Edition == "VM"
[Types]
Name: "vm"; Description: "单台虚拟机验收（服务端、申请端、输出端）"
Name: "office"; Description: "仅安装申请客户端"

[Components]
Name: "desktop"; Description: "申请客户端"; Types: vm office; Flags: fixed
Name: "vm"; Description: "本地服务端、数据库与输出端"; Types: vm

#else
[Types]
Name: "fixed"; Description: "FileExport {#Edition}"
[Components]
#if Edition != "Server"
Name: "desktop"; Description: "客户端"; Types: fixed; Flags: fixed
#endif
#if Edition != "Office"
Name: "vm"; Description: "后台服务"; Types: fixed; Flags: fixed
#endif
#endif
[Files]
#if Edition == "Office" || Edition == "Output"
Source: "Read-ClientSite.ps1"; Flags: dontcopy
Source: "{tmp}\client-site.json"; DestDir: "{code:InstallRoot}"; Flags: external ignoreversion; Check: HasSite
#endif
Source: "Update-FileExport.ps1"; DestDir: "{tmp}"; Flags: deleteafterinstall
Source: "Uninstall-FileExport.ps1"; DestDir: "{code:InstallRoot}\tools"; Flags: ignoreversion
Source: "release.json"; DestDir: "{code:InstallRoot}"; Flags: ignoreversion
#if Edition != "Office"
Source: "Initialize-FileExportDiagnostics.ps1"; DestDir: "{code:InstallRoot}\tools"; Flags: ignoreversion; Components: vm
#endif
#if Edition != "Server"
Source: "{#Payload}\desktop\*"; DestDir: "{code:InstallRoot}\desktop"; Flags: ignoreversion recursesubdirs createallsubdirs; Components: desktop
#endif
#if Edition == "Server" || Edition == "VM"
Source: "{#Payload}\server\*"; Excludes: "\Tools\LibreOffice\*,\Tools\Poppler\*,\Tools\Tesseract\*,\Tools\Browser\*"; DestDir: "{code:InstallRoot}\server"; Flags: ignoreversion recursesubdirs createallsubdirs; Components: vm
#endif
#if Edition == "Output" || Edition == "VM"
Source: "{#Payload}\station\*"; DestDir: "{code:InstallRoot}\station"; Flags: ignoreversion recursesubdirs createallsubdirs; Components: vm
#endif
#if Edition == "Server" || Edition == "VM"
Source: "Install-FileExportVm.ps1"; DestDir: "{code:InstallRoot}\tools"; Flags: ignoreversion; Components: vm
#endif
#if Edition == "Output" || Edition == "VM"
Source: "Register-FileExportService.ps1"; DestDir: "{code:InstallRoot}\tools"; Flags: ignoreversion; Components: vm
#endif
#if Edition != "Office"
Source: "ServiceRegistration.ps1"; DestDir: "{code:InstallRoot}\tools"; Flags: ignoreversion; Components: vm
#endif
#if Edition != "Office"
Source: "WindowsServerIdentity.ps1"; DestDir: "{code:InstallRoot}\tools"; Flags: ignoreversion; Components: vm
#endif
#if Edition == "Output" || Edition == "VM"
Source: "Set-FileExportUsbPolicy.ps1"; DestDir: "{code:InstallRoot}\tools"; Flags: ignoreversion; Components: vm
#endif
Source: "..\部署与设备接入.md"; DestDir: "{code:InstallRoot}"; Flags: ignoreversion
#if Edition == "Server" || Edition == "VM"
Source: "{#Payload}\server\Tools\LibreOffice\*"; DestDir: "{code:InstallRoot}\server\Tools\LibreOffice"; Flags: ignoreversion recursesubdirs createallsubdirs solidbreak; Components: vm; Check: NeedBundle('LibreOffice')
#endif
#if Edition == "Server" || Edition == "VM"
Source: "{#Payload}\server\Tools\Tesseract\*"; DestDir: "{code:InstallRoot}\server\Tools\Tesseract"; Flags: ignoreversion recursesubdirs createallsubdirs solidbreak; Components: vm; Check: NeedBundle('Tesseract')
#endif
#if Edition == "Server" || Edition == "VM"
Source: "{#Payload}\server\Tools\Poppler\*"; DestDir: "{code:InstallRoot}\server\Tools\Poppler"; Flags: ignoreversion recursesubdirs createallsubdirs solidbreak; Components: vm; Check: NeedBundle('Poppler')
#endif
#if Edition == "Server" || Edition == "VM"
Source: "{#Payload}\server\Tools\Browser\*"; DestDir: "{code:InstallRoot}\server\Tools\Browser"; Flags: ignoreversion recursesubdirs createallsubdirs solidbreak; Components: vm; Check: NeedBundle('Browser')
#endif
#if Edition == "Server" || Edition == "VM"
Source: "{#PostgreSqlInstaller}"; DestDir: "{code:InstallRoot}\tools"; DestName: "postgresql-installer.exe"; Flags: ignoreversion solidbreak; Components: vm; Check: NeedBundle('PostgreSQL')
#endif

#if Edition == "Output"
Source: "Install-Output.ps1"; DestDir: "{code:InstallRoot}\tools"; Flags: ignoreversion
#endif
#if Edition == "Server"
Source: "{#Clients}\FileExport-Office-x64-{#AppVersion}.exe"; DestDir: "{code:InstallRoot}\server\Downloads"; DestName: "office.exe"; Flags: ignoreversion solidbreak
Source: "{#Clients}\FileExport-Output-x64-{#AppVersion}.exe"; DestDir: "{code:InstallRoot}\server\Downloads"; DestName: "output.exe"; Flags: ignoreversion solidbreak
#endif
[Icons]
#if Edition == "Server" || Edition == "VM"
Name: "{group}\服务端管理网页"; Filename: "https://localhost:7443/"; Components: vm
#endif
Name: "{group}\诊断日志（管理员）"; Filename: "{commonappdata}\FileExportDiagnostics"
Name: "{group}\卸载文件外发管控系统 · {#InstallLabel}"; Filename: "{uninstallexe}"; WorkingDir: "{app}"
#if Edition == "Office" || Edition == "VM"
Name: "{group}\文件外发申请和审批"; Filename: "{app}\desktop\DesktopClient.exe"; Parameters: "{code:ServerAddress}"; IconFilename: "{app}\desktop\office.ico"; AppUserModelID: "FileExport.Office"; Components: desktop
Name: "{commondesktop}\文件外发申请和审批"; Filename: "{app}\desktop\DesktopClient.exe"; Parameters: "{code:ServerAddress}"; IconFilename: "{app}\desktop\office.ico"; AppUserModelID: "FileExport.Office"; Components: desktop
#endif
#if Edition == "Output" || Edition == "VM"
Name: "{group}\文件外发输出端"; Filename: "{app}\desktop\DesktopClient.exe"; Parameters: "{code:ServerAddress} --station"; IconFilename: "{app}\desktop\output.ico"; AppUserModelID: "FileExport.Output"; Components: vm
Name: "{commondesktop}\文件外发输出端"; Filename: "{app}\desktop\DesktopClient.exe"; Parameters: "{code:ServerAddress} --station"; IconFilename: "{app}\desktop\output.ico"; AppUserModelID: "FileExport.Output"; Components: vm
#endif
#if Edition == "VM"
Name: "{group}\单机验收账号"; Filename: "{commonappdata}\FileExportVM\Accounts.txt"; Components: vm
#endif

#if Edition == "Office" || Edition == "VM"
[Registry]
; 多选文件通过同一个 DropTarget 交给客户端，卸载时删除本程序的菜单和类注册。
Root: HKLM; Subkey: "Software\Classes\*\shell\FileExport.Request"; ValueType: string; ValueName: ""; ValueData: "申请文件外发"; Flags: uninsdeletekey; Components: desktop
Root: HKLM; Subkey: "Software\Classes\*\shell\FileExport.Request"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\desktop\office.ico"; Components: desktop
Root: HKLM; Subkey: "Software\Classes\*\shell\FileExport.Request"; ValueType: string; ValueName: "MultiSelectModel"; ValueData: "Player"; Components: desktop
Root: HKLM; Subkey: "Software\Classes\*\shell\FileExport.Request\DropTarget"; ValueType: string; ValueName: "CLSID"; ValueData: "{{BCCF50C6-94D0-4C0F-B25F-AD19092616D8}"; Components: desktop
Root: HKLM; Subkey: "Software\Classes\CLSID\{{BCCF50C6-94D0-4C0F-B25F-AD19092616D8}"; Flags: uninsdeletekey; Components: desktop
Root: HKLM; Subkey: "Software\Classes\CLSID\{{BCCF50C6-94D0-4C0F-B25F-AD19092616D8}\LocalServer32"; ValueType: string; ValueName: ""; ValueData: """{app}\desktop\DesktopClient.exe"" ""{code:ServerAddress}"""; Components: desktop
#endif

[UninstallDelete]
Type: files; Name: "{app}\client-site.json"
Type: files; Name: "{app}\tools\Uninstall-FileExport.ps1"
Type: dirifempty; Name: "{app}\tools"
Type: dirifempty; Name: "{app}"

[Code]
var
  SiteAddress: String;
  OptionsPage: TInputQueryWizardPage;
  Upgrading: Boolean;
  PreviousVersion, Bundles, UpgradeError: String;
  CleanupNeedsRestart: Boolean;

function HasSite: Boolean;
begin
  Result := SiteAddress <> '';
end;

function NeedBundle(Name: String): Boolean;
begin
  Result := (not Upgrading) or (Pos('|' + Lowercase(Name) + '|', Bundles) > 0);
end;

procedure UpgradeProgress(const S: String; const Error, FirstLine: Boolean);
begin
  Log(S);
  if Error and (UpgradeError = '') then UpgradeError := S;
  if Pos('COMPARE=', S) = 1 then WizardForm.StatusLabel.Caption := '正在核对程序文件  ' + Copy(S, 9, 30)
  else if Pos('COPY=', S) = 1 then WizardForm.StatusLabel.Caption := '正在更新文件  ' + Copy(S, 6, 30)
  else if S = 'STEP=STOP' then WizardForm.StatusLabel.Caption := '正在停止旧版服务…'
  else if S = 'STEP=DATABASE' then WizardForm.StatusLabel.Caption := '正在检查数据库版本…'
  else if S = 'STEP=START' then WizardForm.StatusLabel.Caption := '正在启动新版服务…';
end;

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

function HasServer: Boolean;
begin
#if Edition == "Server"
  Result := True;
#elif Edition == "VM"
  Result := WizardIsComponentSelected('vm');
#else
  Result := False;
#endif
end;

procedure InitializeWizard;
var
  Captured: TExecOutput;
  Code: Integer;
  Args: String;
begin
#if Edition == "Office" || Edition == "Output"
  ExtractTemporaryFile('Read-ClientSite.ps1');
  Args := '-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "' +
    ExpandConstant('{tmp}\Read-ClientSite.ps1') + '" -Installer "' + ExpandConstant('{srcexe}') + '"';
  if not ExecAndCaptureOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Args,
      ExpandConstant('{tmp}'), SW_HIDE, ewWaitUntilTerminated, Code, Captured) or (Code <> 0) then
    RaiseException('无法读取安装包的站点配置，请从服务器重新下载。');
  if GetArrayLength(Captured.StdOut) > 0 then SiteAddress := Trim(Captured.StdOut[0]);
#endif
  OptionsPage := CreateInputQueryPage(wpSelectComponents, '连接设置', '配置客户端地址',
    '请填写业务服务器的 HTTPS 地址。');
  OptionsPage.Add('已有服务器 HTTPS 地址：', False);
  OptionsPage.Values[0] := GetPreviousData('ServerAddress', 'https://localhost:7443/');
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := (PageID = OptionsPage.ID) and (HasServer or HasSite);
end;

function ServerAddress(Param: String): String;
begin
  if HasServer then Result := 'https://localhost:7443/'
  else if HasSite then Result := SiteAddress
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
  if (CurPageID = wpSelectComponents) and HasServer and ('{#Edition}' = 'VM') and
     not FileExists(ExpandConstant('{app}\server\Server.exe')) then begin
    Result := MsgBox('单机测试模式将禁用本机普通 USB 存储驱动。请仅在专用测试机或虚拟机安装，确认没有正在使用的移动存储设备。是否继续？',
      mbConfirmation, MB_YESNO) = IDYES;
    Exit;
  end;
  if HasServer then Exit;
  if HasSite then begin
    if CurPageID <> wpReady then Exit;
  end else if CurPageID <> OptionsPage.ID then Exit;
  if ('{#Edition}' = 'Output') and not FileExists(ExpandConstant('{app}\station\StationService.exe')) then
    if MsgBox('专用输出端会停用普通 USB 存储。请确认这台电脑是专用输出机。', mbConfirmation, MB_YESNO) <> IDYES then begin Result := False; Exit; end;
  Value := ServerAddress('');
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

const
  UninstallKey = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{71803F8E-48B3-48C4-AC3A-4591BD162050}_is1';

procedure LogUninstallEntry;
var
  Name, Command: String;
  Flag: Cardinal;
begin
  { 区分卸载文件缺失、系统登记缺失及隐藏标记，沿用 Inno 的同一卸载项。 }
  if not FileExists(ExpandConstant('{uninstallexe}')) then Log('Uninstaller executable missing.');
  if RegQueryStringValue(HKLM64, UninstallKey, 'DisplayName', Name) and
     RegQueryStringValue(HKLM64, UninstallKey, 'UninstallString', Command) then
    Log('Windows uninstall entry: ' + Name + ' -> ' + Command)
  else Log('Windows uninstall entry missing or incomplete.');
  if RegQueryDWordValue(HKLM64, UninstallKey, 'SystemComponent', Flag) and (Flag <> 0) then
    Log('Windows uninstall entry hidden: SystemComponent.');
  if RegQueryDWordValue(HKLM64, UninstallKey, 'NoRemove', Flag) and (Flag <> 0) then
    Log('Windows uninstall disabled: NoRemove.');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  OldPath: String;
  WasServer, Planned: Boolean;
  Captured: TExecOutput;
  Code, I: Integer;
  Args: String;
begin
  Result := '';
  Upgrading := RegQueryStringValue(HKLM64, UninstallKey, 'DisplayVersion', PreviousVersion);
  if not Upgrading then Exit;
  if RegQueryStringValue(HKLM64, UninstallKey, 'InstallLocation', OldPath) and (OldPath <> '') and
     (CompareText(RemoveBackslashUnlessRoot(OldPath), ExpandConstant('{app}')) <> 0) then begin
    Result := '请使用原安装目录升级：' + OldPath;
    Exit;
  end;
  WasServer := FileExists(ExpandConstant('{app}\server\Server.exe'));
  if (WasServer <> HasServer) or
     (FileExists(ExpandConstant('{app}\station\StationService.exe')) <> (('{#Edition}' = 'Output') or (HasServer and ('{#Edition}' = 'VM')))) then
    Result := '请选用原安装类型升级。';
  if (Result <> '') or not WasServer then Exit;
  ExtractTemporaryFile('Update-FileExport.ps1');
  ExtractTemporaryFile('release.json');
  Args := '-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "' +
    ExpandConstant('{tmp}\Update-FileExport.ps1') + '" -Plan -AppDir "' + ExpandConstant('{app}') +
    '" -Payload "' + ExpandConstant('{tmp}') + '" -PreviousVersion "' + PreviousVersion + '"';
  Bundles := '|';
  Planned := False;
  if ExecAndCaptureOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Args,
      ExpandConstant('{tmp}'), SW_HIDE, ewWaitUntilTerminated, Code, Captured) and (Code = 0) then
    for I := 0 to GetArrayLength(Captured.StdOut) - 1 do begin
      if Captured.StdOut[I] = 'PLAN_OK' then Planned := True;
      if Pos('BUNDLE=', Captured.StdOut[I]) = 1 then
        Bundles := Bundles + Lowercase(Copy(Captured.StdOut[I], 8, 80)) + '|';
    end;
  if not Planned then begin
    for I := 0 to GetArrayLength(Captured.StdErr) - 1 do Log(Captured.StdErr[I]);
    Result := '无法读取已安装组件信息。' + SetupLogDescription;
  end;
  Log('Upgrade bundles: ' + Bundles);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code, Index: Integer;
  Args, Phase, Failure, Line: String;
  Captured: TExecOutput;
  Started: Boolean;
begin
  if CurStep <> ssPostInstall then Exit;
  LogUninstallEntry;
  if Upgrading then begin
    WizardForm.StatusLabel.Caption := '正在比较版本并更新变化的文件…';
    Args := '-NoProfile -ExecutionPolicy RemoteSigned -File "' +
      ExpandConstant('{tmp}\Update-FileExport.ps1') + '" -AppDir "' + ExpandConstant('{app}') +
      '" -Payload "' + ExpandConstant('{tmp}\next') + '" -PreviousVersion "' + PreviousVersion + '"';
    UpgradeError := '';
    WizardForm.ProgressGauge.Style := npbstMarquee;
    Started := ExecAndLogOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
      Args, ExpandConstant('{tmp}'), SW_HIDE, ewWaitUntilTerminated, Code, @UpgradeProgress);
    WizardForm.ProgressGauge.Style := npbstNormal;
    if not Started or (Code <> 0) then
      RaiseException('升级未完成。' + UpgradeError + #13#10 + SetupLogDescription);
    Exit;
  end;
#if Edition == "Output"
  WizardForm.StatusLabel.Caption := '正在配置专用输出服务…';
  Args := '-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "' +
    ExpandConstant('{app}\tools\Install-Output.ps1') + '" -AppDir "' + ExpandConstant('{app}') +
    '" -ServerUrl "' + ServerAddress('') + '"';
#else
  if not HasServer then Exit;
  WizardForm.StatusLabel.Caption := '正在初始化本机数据库、账号与服务，请稍候…';
  Args := '-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "' + ExpandConstant('{app}\tools\Install-FileExportVm.ps1') +
    '" -AppDir "' + ExpandConstant('{app}') + '" -PostgreSqlInstaller "' +
    ExpandConstant('{app}\tools\postgresql-installer.exe') + '"';
#if Edition == "Server"
  Args := Args + ' -ServerOnly';
#endif
#endif
  Log('Configuring FileExport services.');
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
    RaiseException('安装配置失败，阶段 ' + Phase + '，退出码 ' + IntToStr(Code) +
      '。' + #13#10 + Failure + #13#10 + SetupLogDescription);
  end;
end;

function InitializeUninstall: Boolean;
begin
  Result := True;
end;

var
  UninstallFailure: String;
  UninstallNotice: String;

procedure UninstallProgress(const S: String; const Error, FirstLine: Boolean);
begin
  Log(S);
  if Pos('FILEEXPORT_NOTICE: ', S) = 1 then
    UninstallNotice := Copy(S, Length('FILEEXPORT_NOTICE: ') + 1, 500);
  if Pos('FILEEXPORT_PROGRESS: ', S) = 1 then begin
    UninstallProgressForm.StatusLabel.Caption := Copy(S, 22, Length(S));
    UninstallProgressForm.Update;
  end;
  { ExecAndLogOutput 将标准输出和错误流合并，Error 只标记捕获失败。 }
  if Pos('FILEEXPORT_UNINSTALL_FAILED: ', S) = 1 then
    UninstallFailure := Copy(S, Length('FILEEXPORT_UNINSTALL_FAILED: ') + 1, 800)
  else if Error and (UninstallFailure = '') then UninstallFailure := S;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Code, Index, Choice: Integer;
  KeepData, Started: Boolean;
  Script, Args, Failure: String;
begin
  if CurUninstallStep <> usUninstall then Exit;
  KeepData := True;
  for Index := 1 to ParamCount do
    if CompareText(ParamStr(Index), '/PURGEDATA') = 0 then KeepData := False;
  if not UninstallSilent then begin
#if Edition == "Client" || Edition == "Output"
    Choice := MsgBox('是否保留本机的终端身份和配置？' + #13#10 +
      '是：保留终端身份，供重新安装使用。' + #13#10 +
      '否：停用本机终端，删除本地数据、证书和配置。' + #13#10 +
#elif Edition == "Office"
    Choice := MsgBox('是否保留本机的办公端用户数据？' + #13#10 +
      '是：保留本机用户数据。' + #13#10 +
      '否：删除本机所有用户的办公端数据和日志。' + #13#10 +
#else
    Choice := MsgBox('是否保留业务数据及配置？' + #13#10 +
      '是：保留数据，供重新安装使用。' + #13#10 +
      '否：彻底删除数据库、业务文件及配置。' + #13#10 +
#endif
      '取消：退出卸载。', mbConfirmation, MB_YESNOCANCEL);
    if Choice = IDCANCEL then Abort;
    KeepData := Choice = IDYES;
    if not KeepData then
      if MsgBox('彻底删除的数据无法恢复，是否继续？', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) <> IDYES then Abort;
  end;
  Script := ExpandConstant('{app}\tools\Uninstall-FileExport.ps1');
  if not FileExists(Script) then begin
    Log('Missing complete uninstall helper.');
    SuppressibleMsgBox('缺少卸载清理程序，请重新安装本版本后再卸载。', mbError, MB_OK, IDOK);
    Abort;
  end;
  Args := '-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "' + Script +
    '" -AppDir "' + ExpandConstant('{app}') + '"';
  if KeepData then Args := Args + ' -KeepData';
#if Edition == "Client" || Edition == "Output"
  if not KeepData then Args := Args + ' -DeactivateStation';
#endif
  Args := Args + ' -Edition {#Edition}';
  UninstallFailure := '';
  UninstallProgressForm.StatusLabel.Caption := '正在准备卸载…';
  UninstallProgressForm.ProgressBar.Style := npbstMarquee;
  UninstallProgressForm.Update;
  try
    Started := ExecAndLogOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
      Args, ExpandConstant('{tmp}'), SW_HIDE, ewWaitUntilTerminated, Code, @UninstallProgress);
  finally
    UninstallProgressForm.ProgressBar.Style := npbstNormal;
  end;
  if not Started then begin
    Log('Could not start complete uninstall helper.');
    SuppressibleMsgBox('无法启动彻底卸载程序。', mbError, MB_OK, IDOK);
    Abort;
  end;
  if (Code <> 0) and (Code <> 3010) then begin
    Failure := UninstallFailure;
    if Failure = '' then Failure := '清理程序退出码：' + IntToStr(Code);
    SuppressibleMsgBox('卸载尚未完成。请处理以下问题后重新卸载：' + #13#10 + Failure, mbError, MB_OK, IDOK);
    Abort;
  end;
  CleanupNeedsRestart := Code = 3010;
  if UninstallNotice <> '' then SuppressibleMsgBox(UninstallNotice, mbInformation, MB_OK, IDOK);
end;

function UninstallNeedRestart: Boolean;
begin
  Result := CleanupNeedsRestart;
end;
