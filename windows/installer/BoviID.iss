#ifndef PublishDir
  #define PublishDir "..\publish"
#endif
#ifndef BuildOutput
  #define BuildOutput "..\dist"
#endif
#define AppVersion GetVersionNumbersString(PublishDir + "\BoviID.exe")

[Setup]
AppId=BoviID.Windows
AppName=BoviID
AppVersion={#AppVersion}
AppPublisher=BoviID
DefaultDirName={localappdata}\Programs\BoviID
DefaultGroupName=BoviID
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputDir={#BuildOutput}
OutputBaseFilename=BoviID-Setup-win-x64
SetupIconFile=..\BoviID.Windows\Assets\BoviID.ico
UninstallDisplayIcon={app}\BoviID.exe
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#PublishDir}\BoviID.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\createdump.exe"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist
Source: "{#PublishDir}\BoviID.deps.json"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\BoviID.runtimeconfig.json"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\Demo.xlsx"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\*.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\*.resources.dll"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs
Source: "{#PublishDir}\licenses\*.txt"; DestDir: "{app}\licenses"; Flags: ignoreversion recursesubdirs
Source: "..\shared\assets\*-LICENSE.txt"; DestDir: "{app}\licenses"; Flags: ignoreversion

[Icons]
Name: "{group}\BoviID"; Filename: "{app}\BoviID.exe"; WorkingDir: "{app}"
Name: "{userdesktop}\BoviID"; Filename: "{app}\BoviID.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\BoviID.exe"; Description: "{cm:LaunchProgram,BoviID}"; Flags: nowait postinstall skipifsilent unchecked
