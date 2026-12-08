#ifndef Payload
  #error Set Payload to the full path of the staged app.
#endif
#ifndef OutputFolder
  #error Set OutputFolder to the full path for the installer.
#endif
#ifndef PaperworkVersion
  #define PaperworkVersion "1.4.0"
#endif

[Setup]
AppId={{D0D256F3-A774-4AB9-8E14-B3CA109E9ED6}
AppName=Paperwork
AppVersion={#PaperworkVersion}
VersionInfoVersion={#PaperworkVersion}
AppPublisher=Paperwork
DefaultDirName={localappdata}\Programs\Paperwork
DefaultGroupName=Paperwork
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\Paperwork.exe
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
PrivilegesRequired=lowest
WizardStyle=modern
SetupIconFile=Paperwork.ico
OutputDir={#OutputFolder}
OutputBaseFilename=Paperwork-Setup-x64
Compression=lzma2
SolidCompression=yes
CloseApplications=yes
RestartApplications=no

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[Files]
Source: "{#Payload}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Paperwork"; Filename: "{app}\Paperwork.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\Paperwork"; Filename: "{app}\Paperwork.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\Paperwork.exe"; Description: "Open Paperwork"; WorkingDir: "{app}"; Flags: nowait postinstall skipifsilent
