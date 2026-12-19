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
AppPublisher=WizardWork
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
Name: "contextmenu"; Description: "Add ""Open in TagShelf"" and ""Edit with TagShelf"" to File Explorer right-click menu"; GroupDescription: "Windows Explorer integration:"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\TagShelf"; Filename: "{app}\TagShelf.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\TagShelf"; Filename: "{app}\TagShelf.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
; Classic File Explorer context menu (HKCU, no elevation needed; under "Show more options" on Windows 11)
Root: HKCU; Subkey: "Software\Classes\Directory\shell\TagShelf.Open"; ValueType: string; ValueData: "Open in TagShelf"; Flags: uninsdeletekey; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\shell\TagShelf.Open"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\TagShelf.exe"",0"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\shell\TagShelf.Open\command"; ValueType: string; ValueData: """{app}\TagShelf.exe"" --open-folder ""%1"""; Tasks: contextmenu

Root: HKCU; Subkey: "Software\Classes\Directory\Background\shell\TagShelf.Open"; ValueType: string; ValueData: "Open in TagShelf"; Flags: uninsdeletekey; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\Background\shell\TagShelf.Open"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\TagShelf.exe"",0"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\Background\shell\TagShelf.Open\command"; ValueType: string; ValueData: """{app}\TagShelf.exe"" --open-folder ""%V"""; Tasks: contextmenu

; "Edit with TagShelf" for supported photo & video extensions
#define AddMediaVerb(str Ext) \
  "Root: HKCU; Subkey: ""Software\Classes\SystemFileAssociations\" + Ext + "\shell\TagShelf.Edit""; ValueType: string; ValueData: ""Edit with TagShelf""; Flags: uninsdeletekey; Tasks: contextmenu" + NewLine + \
  "Root: HKCU; Subkey: ""Software\Classes\SystemFileAssociations\" + Ext + "\shell\TagShelf.Edit""; ValueType: string; ValueName: ""Icon""; ValueData: """"""{app}\TagShelf.exe"""",0""; Tasks: contextmenu" + NewLine + \
  "Root: HKCU; Subkey: ""Software\Classes\SystemFileAssociations\" + Ext + "\shell\TagShelf.Edit\command""; ValueType: string; ValueData: """"""{app}\TagShelf.exe"""" --edit """"%1""""""; Tasks: contextmenu"

#emit AddMediaVerb(".jpg")
#emit AddMediaVerb(".jpeg")
#emit AddMediaVerb(".png")
#emit AddMediaVerb(".tiff")
#emit AddMediaVerb(".tif")
#emit AddMediaVerb(".webp")
#emit AddMediaVerb(".heic")
#emit AddMediaVerb(".heif")
#emit AddMediaVerb(".avif")
#emit AddMediaVerb(".bmp")
#emit AddMediaVerb(".mp4")
#emit AddMediaVerb(".mov")
#emit AddMediaVerb(".m4v")
#emit AddMediaVerb(".webm")
#emit AddMediaVerb(".mkv")

; "Open with" application registration
Root: HKCU; Subkey: "Software\Classes\Applications\TagShelf.exe"; ValueType: string; ValueName: "FriendlyAppName"; ValueData: "TagShelf"; Flags: uninsdeletekey; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Applications\TagShelf.exe\shell\open\command"; ValueType: string; ValueData: """{app}\TagShelf.exe"" --edit ""%1"""; Tasks: contextmenu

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
