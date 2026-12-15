#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif

#ifndef PublishDir
  #define PublishDir "..\publish\self-contained"
#endif

#ifndef OutputDir
  #define OutputDir "..\publish\release"
#endif

[Setup]
AppId={{9A7B3D21-6C4E-4B18-8E5D-2F4A1C9E7B34}
AppName=TagShelf
AppVersion={#AppVersion}
AppVerName=TagShelf {#AppVersion}
VersionInfoVersion={#AppVersion}
AppPublisher=Bikram Agarwal
AppPublisherURL=https://github.com/bikram-agarwal/TagShelf
AppSupportURL=https://github.com/bikram-agarwal/TagShelf/issues
DefaultDirName={localappdata}\Programs\TagShelf
DefaultGroupName=TagShelf
AllowNoIcons=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupIconFile=..\src\TagShelf.App\Assets\AppIcon.ico
UninstallDisplayIcon={app}\TagShelf.exe
OutputDir={#OutputDir}
OutputBaseFilename=TagShelf-v{#AppVersion}-win-x64-setup
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern dynamic windows11
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\TagShelf"; Filename: "{app}\TagShelf.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\TagShelf"; Filename: "{app}\TagShelf.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\TagShelf.exe"; Description: "{cm:LaunchProgram,TagShelf}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\TagShelf.exe"; Flags: nowait; Check: ShouldRelaunchAfterUpdate

[Code]
function ShouldRelaunchAfterUpdate: Boolean;
var
  Index: Integer;
begin
  Result := False;
  for Index := 1 to ParamCount do
  begin
    if CompareText(ParamStr(Index), '/RELAUNCH') = 0 then
    begin
      Result := True;
      Exit;
    end;
  end;
end;
