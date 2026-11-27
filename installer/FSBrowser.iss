; FS Browser installer (Inno Setup 6). Build: ISCC.exe installer\FSBrowser.iss
; Expects the published app in ..\..\FSBrowser-publish (dotnet publish -c Release -p:Platform=x64 -r win-x64 -o ..\FSBrowser-publish)

#define AppName "FS Browser"
#define AppVersion "0.2.0"
#define AppExe "FSBrowser.exe"
#define SourceDir "..\..\FSBrowser-publish"

[Setup]
AppId={{6F1D2B7A-3C54-4E0B-9A71-5F0B8C0A1E01}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=Fawaz
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; Per-user install: no admin prompt, which suits sharing with friends.
PrivilegesRequired=lowest
OutputDir=..\..\FSBrowser-installer
OutputBaseFilename=FSBrowser-Setup-{#AppVersion}
SetupIconFile=..\Assets\fs-logo.ico
UninstallDisplayIcon={app}\{#AppExe}
Compression=lzma2/max
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern
CloseApplications=yes

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent
