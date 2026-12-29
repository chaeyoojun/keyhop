; KeyHop Windows installer (Inno Setup 6)
#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif

[Setup]
AppId={{3F6A2D41-7B0E-4E7A-9C1D-5A4E8B2F9D10}
AppName=KeyHop
AppVersion={#AppVersion}
AppPublisher=chaeyoojun
AppPublisherURL=https://github.com/chaeyoojun/keyhop
DefaultDirName={autopf}\KeyHop
DefaultGroupName=KeyHop
DisableProgramGroupPage=yes
OutputDir=..\dist
OutputBaseFilename=KeyHop-Setup
Compression=lzma2
SolidCompression=yes
PrivilegesRequired=admin
UninstallDisplayIcon={app}\KeyHop.exe
LicenseFile=..\LICENSE
SetupIconFile=..\windows\keyhop.ico

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
#if FileExists(AddBackslash(CompilerPath) + "Languages\Korean.isl")
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"
#endif

[Tasks]
Name: "autostart"; Description: "Start KeyHop when Windows starts"

[Files]
Source: "..\windows\KeyHop.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\KeyHop"; Filename: "{app}\KeyHop.exe"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "KeyHop"; ValueData: """{app}\KeyHop.exe"""; Flags: uninsdeletevalue; Tasks: autostart

[Run]
; Allow the MacBook to connect through Windows Firewall
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""KeyHop"""; Flags: runhidden
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""KeyHop"" dir=in action=allow program=""{app}\KeyHop.exe"" enable=yes profile=any"; Flags: runhidden
Filename: "{app}\KeyHop.exe"; Description: "Launch KeyHop"; Flags: nowait postinstall skipifsilent runasoriginaluser
; After an in-app update (silent install) start the new version again
Filename: "{app}\KeyHop.exe"; Flags: nowait runasoriginaluser; Check: WizardSilent

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/im KeyHop.exe /f"; Flags: runhidden; RunOnceId: "KillApp"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""KeyHop"""; Flags: runhidden; RunOnceId: "DelFirewall"

[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
  OldUninstall: String;
begin
  // Stop a running copy so the exe can be replaced
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/im KeyHop.exe /f', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  // Remove the previous version that was published under the old name (KBShare). Its settings are kept and reused.
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/im KBShare.exe /f', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  if RegQueryStringValue(HKLM, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{8E0B7C0E-6C1B-4C59-9C55-2B1C6F6E5A11}_is1', 'UninstallString', OldUninstall) then
    Exec(RemoveQuotes(OldUninstall), '/VERYSILENT /NORESTART', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'KBShare');
  Result := '';
end;
