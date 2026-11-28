#define MyAppName "SHIMMO Audio Control"
#define MyAppVersion "0.1.0"
#define MyAppExeName "SHIMMO.AudioControl.exe"
[Setup]
AppId={{B1E42A12-8D6D-48CE-8B1B-AC0F3B4D2E71}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
DefaultDirName={autopf}\SHIMMO Audio Control
DefaultGroupName=SHIMMO Audio Control
OutputDir=release
OutputBaseFilename=SHIMMO-Audio-Control-Setup
ArchitecturesInstallIn64BitMode=x64
ArchitecturesAllowed=x64
PrivilegesRequired=admin
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
[Files]
Source: "publish\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: recursesubdirs ignoreversion
[Icons]
Name: "{group}\SHIMMO Audio Control"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\SHIMMO Audio Control"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon
[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; Flags: unchecked
[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Запустить SHIMMO Audio Control"; Flags: postinstall nowait skipifsilent
