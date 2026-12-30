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
; No choice of folder, because [InstallDelete] would empty a "wwwroot" that belongs to something else.
DisableDirPage=yes
DisableProgramGroupPage=yes
CloseApplications=yes
ChangesAssociations=yes
UninstallDisplayIcon={app}\{#Exe}
SetupIconFile=..\MarkdownViewer.Desktop\Assets\AppIcon.ico
OutputBaseFilename=MarkdownViewerSetup
SolidCompression=yes
WizardStyle=modern

[InstallDelete]
; Files that a newer version no longer has would otherwise stay and be served.
Type: filesandordirs; Name: "{app}\wwwroot"

[Files]
; Left out: what only the web app or a developer uses.
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "\SampleDocs,\MarkdownViewer.exe,\NuGet.Config,\appsettings.Development.json,*.pdb"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{userprograms}\Markdown Viewer"; Filename: "{app}\{#Exe}"

[Registry]
; Not "Applications\{exe}": every copy of the app shares that key, and it may be the user's default for .md.
#define DocumentKey "Software\Classes\MarkdownViewer.Document"
Root: HKCU; Subkey: "{#DocumentKey}"; ValueType: string; ValueData: "Markdown document"; Flags: uninsdeletekey
Root: HKCU; Subkey: "{#DocumentKey}\DefaultIcon"; ValueType: string; ValueData: """{app}\{#Exe}"",0"
Root: HKCU; Subkey: "{#DocumentKey}\shell\open"; ValueType: string; ValueName: "FriendlyAppName"; ValueData: "Markdown Viewer"
Root: HKCU; Subkey: "{#DocumentKey}\shell\open\command"; ValueType: string; ValueData: """{app}\{#Exe}"" ""%1"""

; The keys of the file types are shared with other programs: only our own value is added and removed.
#sub FileType
Root: HKCU; Subkey: "Software\Classes\{#Ext}\OpenWithProgids"; ValueType: string; ValueName: "MarkdownViewer.Document"; ValueData: ""; Flags: uninsdeletevalue
#endsub
#define Ext ".md"
#expr FileType
#define Ext ".markdown"
#expr FileType
#define Ext ".mdx"
#expr FileType
