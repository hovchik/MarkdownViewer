; Publish the desktop app first; see its README.
#define PublishDir SourcePath + "..\MarkdownViewer.Desktop\bin\Release\net10.0-windows\win-x64\publish"
#define Exe "MarkdownViewer.Desktop.exe"

[Setup]
; Never change the id: Windows would treat the next version as a different program.
AppId={{B77E80F6-B92E-4918-B776-5AC241C8E5BD}
AppName=Markdown Viewer
AppVersion={#GetVersionNumbersString(PublishDir + "\" + Exe)}
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
DefaultDirName={localappdata}\Programs\Markdown Viewer
DisableWelcomePage=no
; Not asked again on an upgrade: a new folder would leave the old copy behind.
DisableDirPage=auto
DisableProgramGroupPage=yes
CloseApplications=yes
ChangesAssociations=yes
UninstallDisplayIcon={app}\{#Exe}
SetupIconFile=..\MarkdownViewer.Desktop\Assets\AppIcon.ico
OutputBaseFilename=MarkdownViewerSetup
SolidCompression=yes
WizardStyle=modern

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "associate"; Description: "Open .md, .markdown and .mdx files with Markdown Viewer"; GroupDescription: "File types:"

[InstallDelete]
; Files that a newer version no longer has would otherwise stay and be served. In a chosen folder, "wwwroot" may be someone else's.
Type: filesandordirs; Name: "{app}\wwwroot"; Check: FileExists(ExpandConstant('{app}\{#Exe}'))

[Files]
; Left out: what only the web app or a developer uses.
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "\SampleDocs,\MarkdownViewer.exe,\NuGet.Config,\appsettings.Development.json,*.pdb"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{userprograms}\Markdown Viewer"; Filename: "{app}\{#Exe}"
Name: "{userdesktop}\Markdown Viewer"; Filename: "{app}\{#Exe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#Exe}"; Description: "{cm:LaunchProgram,Markdown Viewer}"; Flags: postinstall nowait skipifsilent
; Windows lets only the user replace a default program that was chosen before.
Filename: "ms-settings:defaultapps?registeredAppUser=Markdown%20Viewer"; Description: "Open Windows Settings to confirm Markdown Viewer for these file types"; Flags: postinstall shellexec nowait skipifsilent; Tasks: associate; Check: not (IsChosen('.md') and IsChosen('.markdown') and IsChosen('.mdx'))

[Registry]
; Not "Applications\{exe}": every copy of the app shares that key, and it may be the user's default for .md.
#define DocumentKey "Software\Classes\MarkdownViewer.Document"
Root: HKCU; Subkey: "{#DocumentKey}"; ValueType: string; ValueData: "Markdown document"; Flags: uninsdeletekey
Root: HKCU; Subkey: "{#DocumentKey}\DefaultIcon"; ValueType: string; ValueData: """{app}\{#Exe}"",0"
Root: HKCU; Subkey: "{#DocumentKey}\shell\open"; ValueType: string; ValueName: "FriendlyAppName"; ValueData: "Markdown Viewer"
Root: HKCU; Subkey: "{#DocumentKey}\shell\open\command"; ValueType: string; ValueData: """{app}\{#Exe}"" ""%1"""

; Lists the app in Windows Settings under "Default apps".
#define AppKey "Software\Markdown Viewer"
Root: HKCU; Subkey: "{#AppKey}"; Flags: uninsdeletekey
Root: HKCU; Subkey: "{#AppKey}\Capabilities"; ValueType: string; ValueName: "ApplicationName"; ValueData: "Markdown Viewer"
Root: HKCU; Subkey: "{#AppKey}\Capabilities"; ValueType: string; ValueName: "ApplicationDescription"; ValueData: "Reads and edits Markdown documents"
Root: HKCU; Subkey: "Software\RegisteredApplications"; ValueType: string; ValueName: "Markdown Viewer"; ValueData: "{#AppKey}\Capabilities"; Flags: uninsdeletevalue

; The keys of the file types are shared with other programs: only our own value is added and removed.
#sub FileType
Root: HKCU; Subkey: "Software\Classes\{#Ext}\OpenWithProgids"; ValueType: string; ValueName: "MarkdownViewer.Document"; ValueData: ""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "{#AppKey}\Capabilities\FileAssociations"; ValueType: string; ValueName: "{#Ext}"; ValueData: "MarkdownViewer.Document"
Root: HKCU; Subkey: "Software\Classes\{#Ext}"; ValueType: string; ValueData: "MarkdownViewer.Document"; Tasks: associate; Check: IsFree('{#Ext}')
#endsub
#define Ext ".md"
#expr FileType
#define Ext ".markdown"
#expr FileType
#define Ext ".mdx"
#expr FileType

[Code]
{ Another program's entry stays, also one for all users: HKCR shows both. }
function IsFree(Ext: String): Boolean;
var
  Id: String;
begin
  Result := not RegQueryStringValue(HKCR, Ext, '', Id) or (Id = '') or (Id = 'MarkdownViewer.Document');
end;

function IsChosen(Ext: String): Boolean;
var
  Id: String;
begin
  Result := RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\' + Ext + '\UserChoice', 'ProgId', Id)
    and (Id = 'MarkdownViewer.Document');
end;

procedure Release(Ext: String);
var
  Id: String;
begin
  if RegQueryStringValue(HKCU, 'Software\Classes\' + Ext, '', Id) and (Id = 'MarkdownViewer.Document') then
    RegDeleteValue(HKCU, 'Software\Classes\' + Ext, '');
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep <> usUninstall then exit;
  Release('.md');
  Release('.markdown');
  Release('.mdx');
end;
