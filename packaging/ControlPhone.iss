; ControlPhone — Windows installer (Inno Setup 6)
; Build: ISCC.exe /DAppVersion=3.0.1 packaging\ControlPhone.iss
; Input: dist\ControlPhone (dotnet publish -r win-x64 --self-contained, docs already copied)
; Output: dist\ControlPhone-Setup-v<version>-win64.exe

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif

#define AppName "ControlPhone"
#define AppUrl "https://github.com/write2mustaf-cpu/ControlPhone"
#define AppExe "ControlPhone.exe"

[Setup]
; AppId must stay stable across versions so upgrades replace the old install
AppId={{6F1B9A52-3C7E-4E2A-9C1D-2B7A55E0C4D1}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=ControlPhone
AppPublisherURL={#AppUrl}
AppSupportURL={#AppUrl}/blob/main/docs/SUPPORT.md
AppUpdatesURL={#AppUrl}/releases
DefaultDirName={localappdata}\Programs\ControlPhone
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir=..\dist
OutputBaseFilename=ControlPhone-Setup-v{#AppVersion}-win64
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
LicenseFile=..\LICENSE
MinVersion=10.0.17763
CloseApplications=yes
CloseApplicationsFilter=*.exe,*.dll
RestartApplications=no
RestartIfNeededByRun=no
; luôn ghi log cài đặt: khi người dùng báo "cài lỗi", log là thứ duy nhất cho biết chuyện gì đã xảy ra
SetupLogging=yes
; nâng cấp: dùng lại đúng thư mục, tác vụ và ngôn ngữ của lần cài trước
UsePreviousAppDir=yes
UsePreviousTasks=yes
UsePreviousLanguage=yes
UsePreviousSetupType=yes
UsePreviousGroup=yes
AllowUNCPath=no
DirExistsWarning=no
DisableFinishedPage=no
AllowNoIcons=yes
VersionInfoVersion={#AppVersion}.0
VersionInfoProductName={#AppName}
VersionInfoDescription={#AppName} {#AppVersion} — multi-phone control center

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "ar"; MessagesFile: "compiler:Languages\Arabic.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\dist\ControlPhone\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\{#AppName} — Windows install guide"; Filename: "{app}\docs\WINDOWS-INSTALL.md"
Name: "{group}\{#AppName} — AI assistant guide"; Filename: "{app}\docs\AI-ASSISTANT.md"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#StringChange(AppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; data\ holds the user's settings, device names, groups, AI provider entries and chats: never deleted here
Type: filesandordirs; Name: "{app}\logs"
Type: files; Name: "{app}\*.tmp"

[Code]
// ---------------------------------------------------------------------------------------------------
// Kiểm tra sau khi cài: nếu trình diệt virus cách ly ControlPhone.exe, người dùng phải thấy lý do ngay
// tại đây, kèm đường dẫn log — không phải một lối tắt bấm vào rồi "không có gì xảy ra".
// ---------------------------------------------------------------------------------------------------

function IsWin64Arch: Boolean;
begin
  Result := IsWin64;
end;

function InitializeSetup: Boolean;
begin
  Result := True;
  if not IsWin64 then
  begin
    MsgBox('ControlPhone needs 64-bit Windows 10 (1809 or newer) or Windows 11.' + #13#10#13#10 +
           'This PC is running 32-bit Windows, so the program cannot run here.',
           mbError, MB_OK);
    Result := False;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ExePath: String;
  Version: String;
begin
  if CurStep <> ssPostInstall then Exit;
  ExePath := ExpandConstant('{app}\{#AppExe}');
  if not FileExists(ExePath) then
  begin
    MsgBox('ControlPhone.exe was not installed.' + #13#10#13#10 +
           'The most common cause is antivirus software quarantining the program during setup.' + #13#10 +
           'Add the folder below to your antivirus exclusions and run the installer again:' + #13#10 +
           ExpandConstant('{app}') + #13#10#13#10 +
           'Setup log: ' + ExpandConstant('{log}'),
           mbError, MB_OK);
    Exit;
  end;
  Version := GetVersionNumbersString(ExePath);
  if Version = '' then
  begin
    MsgBox('ControlPhone.exe was installed but cannot be read. The download may be damaged; install again from the release page.',
           mbError, MB_OK);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  AutoRun: String;
begin
  if CurUninstallStep <> usPostUninstall then Exit;
  // ứng dụng không tự tạo khoá khởi động cùng Windows, nhưng nếu người dùng từng bật thì dọn ở đây
  AutoRun := 'Software\Microsoft\Windows\CurrentVersion\Run';
  if RegValueExists(HKCU, AutoRun, 'ControlPhone') then
    RegDeleteValue(HKCU, AutoRun, 'ControlPhone');
end;
