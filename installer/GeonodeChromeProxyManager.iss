#ifndef PublishDir
  #error PublishDir must point to the self-contained application
#endif
#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif

[Setup]
AppId={{D94A7A15-7580-43B5-A9E5-9406A76B3D76}
AppName=Geonode Chrome Proxy Manager
AppVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\Geonode Chrome Proxy Manager
DefaultGroupName=Geonode Chrome Proxy Manager
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\GeonodeChromeProxyManager.exe
OutputBaseFilename=Setup
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
MinVersion=10.0.17763
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\extension\*"; DestDir: "{app}\Chrome extension"; Flags: ignoreversion

[Tasks]
Name: desktopicon; Description: "Create a desktop shortcut"; Flags: unchecked

[Icons]
Name: "{autoprograms}\Geonode Chrome Proxy Manager"; Filename: "{app}\GeonodeChromeProxyManager.exe"
Name: "{autodesktop}\Geonode Chrome Proxy Manager"; Filename: "{app}\GeonodeChromeProxyManager.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\GeonodeChromeProxyManager.exe"; Description: "Open Geonode Chrome Proxy Manager"; Flags: nowait postinstall skipifsilent
