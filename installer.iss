; Instalator Inno Setup pentru layout-ul versionat produs de CI.
; Ruleaza dupa ce ai descarcat si dezarhivat SampAccountManager-<versiune>-win-x64.zip
; (folderul publish/ trebuie sa contina SampAccountManager.exe, current.txt si versions\).
; Compilare: iscc installer.iss
; CI poate suprascrie versiunea cu: iscc /dMyAppVersion=1.3.0 installer.iss

#define MyAppName "SA-MP Account Manager"
#define MyAppVersion "1.2.0"
#define MyAppPublisher "Silviu Balaceanu"
#define MyAppURL "https://github.com/SilviuBalaceanu/samp-account-manager"
#define MyAppExeName "SampAccountManager.exe"

[Setup]
AppId={{B7E2C1A4-9D13-4F6B-9F81-3C5A7E2D1B40}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
; Instalare per-user: nu cere Administrator la install. Launcherul cere elevate
; prin manifest cand utilizatorul porneste aplicatia (necesar pentru Wintun).
PrivilegesRequired=lowest
DefaultDirName={localappdata}\SampAccountManager
DefaultGroupName={#MyAppName}
OutputDir=setup
OutputBaseFilename=SampAccountManager-{#MyAppVersion}-setup
SetupIconFile=src\SampAccountManager.WPF\Resources\logo.ico
UninstallIconFile=src\SampAccountManager.WPF\Resources\logo.ico
Compression=lzma
SolidCompression=yes
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\{#MyAppExeName}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; recursesubdirs pastreaza versions\<versiune>\ intact. Data/, logs/ si backups/
; se creeaza de aplicatie la prima rulare, deci nu sunt suprascrise la update/install.
Source: "publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"; IconIndex: 0
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"; IconIndex: 0; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent
