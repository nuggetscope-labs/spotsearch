; SpotSearch installer (Inno Setup 6). Built by build.ps1.
; Installs for the current user only: no administrator rights, nothing written outside the user profile.

#define AppName "SpotSearch"
#define AppVersion "2.2.0"
#define AppPublisher "SpotSearch contributors"
#define AppExe "SpotSearch.exe"
#define SrcDir "..\build\app"

[Setup]
AppId={{6C1F3B2A-8E44-4D5B-9A7E-2F0C51D7A9B3}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
VersionInfoVersion=2.2.0.0
VersionInfoCompany={#AppPublisher}
VersionInfoDescription={#AppName} Setup
VersionInfoProductName={#AppName}
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputDir=..\dist
OutputBaseFilename=SpotSearch-Setup
SetupIconFile=SpotSearch.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
AppMutex=SpotSearch.SingleInstance
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"; Flags: unchecked
Name: "autostart"; Description: "Start SpotSearch when Windows starts (recommended, so Alt+Space always works)"; GroupDescription: "Startup:"

[Files]
Source: "{#SrcDir}\*.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SrcDir}\*.dll"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{userdesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "SpotSearch"; ValueData: """{app}\{#AppExe}"" --minimized"; Tasks: autostart; Flags: uninsdeletevalue

[Run]
Filename: "{app}\{#AppExe}"; Description: "Start SpotSearch now"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; Index, settings and log
Type: filesandordirs; Name: "{localappdata}\SpotSearch"

[Code]
const
  WM_CLOSE = $0010;

{ Politely ask a running SpotSearch to quit (it saves its index), then wait up to 10 s. }
procedure CloseRunningApp();
var
  Wnd: HWND;
  I: Integer;
begin
  Wnd := FindWindowByWindowName('SpotSearchMessageWindow');
  if Wnd <> 0 then
  begin
    PostMessage(Wnd, WM_CLOSE, 0, 0);
    for I := 1 to 50 do
    begin
      if not CheckForMutexes('SpotSearch.SingleInstance') then Break;
      Sleep(200);
    end;
    { The process finishes exiting just after it releases the mutex; give Windows a moment to free the files. }
    Sleep(1500);
  end;
end;

function InitializeSetup(): Boolean;
begin
  CloseRunningApp();
  Result := True;
end;

function InitializeUninstall(): Boolean;
begin
  CloseRunningApp();
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  { The app's own Settings can also add the autostart entry, so always remove it on uninstall. }
  if CurUninstallStep = usPostUninstall then
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'SpotSearch');
end;
