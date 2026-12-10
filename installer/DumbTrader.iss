#define MyAppExePath "..\artifacts\publish\win-x86\DumbTrader.exe"

#ifndef AppVersion
  #if FileExists(MyAppExePath)
    #define AppVersion GetStringFileInfo(MyAppExePath, "ProductVersion")
  #endif
#endif
#ifndef AppVersion
  #define AppVersion "1.0.0"
#elif AppVersion == ""
  #undef AppVersion
  #define AppVersion "1.0.0"
#endif

#define MyAppName "DumbTrader"
#define MyAppPublisher "DumbTrader"
#define MyAppExeName "DumbTrader.exe"

[Setup]
AppId={{8E9B7B7E-4D13-4E2A-9F7B-74C49F5D8A11}
AppName={#MyAppName}
AppVersion={#AppVersion}
VersionInfoVersion={#AppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=..\artifacts\installer
OutputBaseFilename=DumbTraderSetup-{#AppVersion}-win-x86
Compression=lzma2/normal
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x86compatible
SetupIconFile=..\Assets\dumbtrader.ico
UninstallDisplayIcon={app}\{#MyAppExeName}

[Languages]
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "..\artifacts\publish\win-x86\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "ensure-codex.ps1"; DestDir: "{app}\installer"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\installer\ensure-codex.ps1"""; Description: "Codex CLI 설치 확인 및 자동 설치 / OpenAI 로그인 안내"; Flags: postinstall waituntilterminated
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[Code]
function IsXingApiInstalled(): Boolean;
begin
  Result :=
    RegKeyExists(HKEY_CLASSES_ROOT, 'TypeLib\{F5CC65C5-2965-451B-A6C4-CBC7B8B4AE08}') or
    RegKeyExists(HKEY_CLASSES_ROOT, 'XA_Session.XASession');
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and (not IsXingApiInstalled()) then
  begin
    MsgBox(
      'LS증권 XingAPI(32-bit COM 컴포넌트)가 이 PC에 등록되어 있지 않습니다.' + #13#10 +
      '실제 증권사 로그인 및 시세/주문을 사용하려면 LS증권 홈페이지에서 XingAPI를 설치해 주세요.',
      mbInformation, MB_OK);
  end;
end;
