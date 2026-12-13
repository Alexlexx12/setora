#define MyAppName "Setora — PA4X Set Manager"
#define MyAppVersion "1.0.23"
#define MyAppPublisher "Setora"
#define MyAppExeName "Setora.exe"

[Setup]
AppId={{A1231DF5-9105-40D3-84E1-99D1C4E85A76}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\Setora
DefaultGroupName=Setora
UninstallDisplayIcon={app}\{#MyAppExeName}
ArchitecturesInstallIn64BitMode=x64
ArchitecturesAllowed=x64
OutputDir=C:\Users\pc\Documents\Codex\2026-12-09\deci-fii-atent-asta-i-proiect\outputs
OutputBaseFilename=Setora-Setup-KBD-1.0.23
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
CloseApplications=yes

[Files]
Source: "C:\Users\pc\Documents\Codex\2026-12-09\deci-fii-atent-asta-i-proiect\work\publish-merge\Setora.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\Setora"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\Setora"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "Creează o scurtătură pe Desktop"; GroupDescription: "Scurtături:"; Flags: unchecked

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Pornește Setora"; Flags: postinstall nowait skipifsilent








