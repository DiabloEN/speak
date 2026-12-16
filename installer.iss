#ifndef PackageRoot
  #error Supply PackageRoot pointing to the prepared Windows distribution.
#endif
#ifndef GovoriVersion
  #error Supply GovoriVersion from Govori.exe.
#endif

[Setup]
AppId={{505DF8D8-FC8C-4F50-B8C5-EC0B97A9E307}
AppName={cm:GovoriName}
AppVersion={#GovoriVersion}
VersionInfoCompany=Govori contributors
VersionInfoDescription=SPEAK! Setup
VersionInfoVersion={#GovoriVersion}.0
AppPublisher=Govori contributors
AppPublisherURL=https://github.com/DiabloEN/speak
DefaultDirName={localappdata}\Programs\Govori
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
AppMutex=Local\Govori.WhisperDnd
CloseApplications=no
DisableWelcomePage=yes
DisableDirPage=yes
DisableProgramGroupPage=yes
ShowLanguageDialog=no
LanguageDetectionMethod=uilanguage
UsePreviousLanguage=no
UninstallDisplayIcon={app}\Govori.exe
SetupIconFile=Govori.ico
WizardSmallImageFile=assets\installer-logo.png
WizardImageFile=assets\installer-panel.png
OutputBaseFilename=Govori-Setup
WizardStyle=modern
Compression=lzma2/fast
SolidCompression=yes

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"

[CustomMessages]
en.GovoriName=SPEAK!
ru.GovoriName=ГОВОРИ!
en.LaunchGovori=Launch SPEAK!
ru.LaunchGovori=Открыть «ГОВОРИ!»

[Files]
Source: "{#PackageRoot}\Govori.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PackageRoot}\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PackageRoot}\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PackageRoot}\Govori-logo.svg"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PackageRoot}\assets\download-windows.svg"; DestDir: "{app}\assets"; Flags: ignoreversion
Source: "{#PackageRoot}\assets\download-portable.svg"; DestDir: "{app}\assets"; Flags: ignoreversion
Source: "{#PackageRoot}\assets\govori-screen.png"; DestDir: "{app}\assets"; Flags: ignoreversion
Source: "{#PackageRoot}\runtime\*"; DestDir: "{app}\runtime"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\ГОВОРИ!"; Filename: "{app}\Govori.exe"; WorkingDir: "{app}"

[Run]
Filename: "{app}\Govori.exe"; Description: "{cm:LaunchGovori}"; Flags: nowait postinstall skipifsilent
