; Build: publish the app to ..\app first, then run ISCC.exe on this file.
#define Version GetVersionNumbersString("..\app\SimpleRecorder.exe")

[Setup]
AppId={{6E0B5C0E-6C39-4B0E-9B57-51C1B7A2D9F4}
AppName=Simple Recorder
AppVersion={#Version}
AppVerName=Simple Recorder
DefaultDirName={autopf}\Simple Recorder
DisableProgramGroupPage=yes
DisableDirPage=no
; Only for this user, so no administrator prompt.
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
; The app holds this while it runs, so setup asks to close it instead of cutting off a recording.
AppMutex=SimpleRecorder-running
SetupIconFile=..\icon.ico
UninstallDisplayIcon={app}\SimpleRecorder.exe
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
OutputDir=..
OutputBaseFilename=SimpleRecorder-Setup

[Tasks]
Name: desktopicon; Description: "Put a shortcut on the desktop"

[InstallDelete]
Type: filesandordirs; Name: "{app}\*.dll"

[Files]
Source: "..\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{autoprograms}\Simple Recorder"; Filename: "{app}\SimpleRecorder.exe"
Name: "{autodesktop}\Simple Recorder"; Filename: "{app}\SimpleRecorder.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\SimpleRecorder.exe"; Description: "Open Simple Recorder"; Flags: nowait postinstall skipifsilent

[Code]
procedure CurStepChanged(Step: TSetupStep);
begin
  if (Step = ssPostInstall) and (FileSearch('ffmpeg.exe', GetEnv('PATH')) = '')
    and not FileExists(ExpandConstant('{localappdata}\Microsoft\WinGet\Links\ffmpeg.exe')) then
    SuppressibleMsgBox('Simple Recorder needs FFmpeg, which was not found on this PC.' + #13#10 + #13#10 +
      'Install it by running this in a terminal:' + #13#10 + 'winget install Gyan.FFmpeg', mbInformation, MB_OK, IDOK);
end;
