[Setup]
AppName=Pro Recording Studio
AppVersion=1.0
DefaultDirName={autopf}\ProStudio
DefaultGroupName=Pro Recording Studio
OutputDir=installer
OutputBaseFilename=ProStudio-Kurulum
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
[Files]
Source: "publish\*"; DestDir: "{app}"; Flags: recursesubdirs
[Icons]
Name: "{group}\Pro Recording Studio"; Filename: "{app}\ProStudio.exe"
Name: "{autodesktop}\Pro Recording Studio"; Filename: "{app}\ProStudio.exe"
