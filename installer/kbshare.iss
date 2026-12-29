; KBShare Windows installer (Inno Setup 6)
#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif

[Setup]
AppId={{8E0B7C0E-6C1B-4C59-9C55-2B1C6F6E5A11}
AppName=KBShare
AppVersion={#AppVersion}
AppPublisher=chaeyoojun
AppPublisherURL=https://github.com/chaeyoojun/kbshare
DefaultDirName={autopf}\KBShare
DefaultGroupName=KBShare
DisableProgramGroupPage=yes
OutputDir=..\dist
OutputBaseFilename=KBShare-Setup
Compression=lzma2
SolidCompression=yes
PrivilegesRequired=admin
UninstallDisplayIcon={app}\KBShare.exe
LicenseFile=..\LICENSE

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
#if FileExists(AddBackslash(CompilerPath) + "Languages\Korean.isl")
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"
#endif

[Tasks]
Name: "autostart"; Description: "Start KBShare when Windows starts"

[Files]
Source: "..\windows\KBShare.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\KBShare"; Filename: "{app}\KBShare.exe"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "KBShare"; ValueData: """{app}\KBShare.exe"""; Flags: uninsdeletevalue; Tasks: autostart

[Run]
; Allow the MacBook to connect through Windows Firewall
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""KBShare"""; Flags: runhidden
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""KBShare"" dir=in action=allow program=""{app}\KBShare.exe"" enable=yes profile=any"; Flags: runhidden
Filename: "{app}\KBShare.exe"; Description: "Launch KBShare"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/im KBShare.exe /f"; Flags: runhidden; RunOnceId: "KillApp"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""KBShare"""; Flags: runhidden; RunOnceId: "DelFirewall"

[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  // Stop a running copy so the exe can be replaced
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/im KBShare.exe /f', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Result := '';
end;
