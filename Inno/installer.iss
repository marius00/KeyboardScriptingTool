; create.bat produces ..\publish via "dotnet publish -r win-x64". Never point this at
; bin\Release: with a RuntimeIdentifier set, the SDK writes the real output to a
; win-x64 subfolder and leaves the parent holding an incomplete copy with no native
; DLLs (e_sqlite3.dll, lua54.dll). Packaging that parent ships an app that dies on
; startup before log4net writes its first line.
#define ApplicationVersion GetFileVersion('..\publish\KST.exe')
#define ProductVersion GetStringFileInfo('..\publish\KST.exe', 'ProductVersion')


[Setup]
AppVerName=KST
AppName=KST (c) EvilSoft
VersionInfoVersion={#ApplicationVersion}
AppId=kst
DefaultDirName={code:DefDirRoot}\KST
Uninstallable=Yes
OutputDir=..\Installer
SetupIconFile=..\kst\icon.ico


[Tasks]
Name: desktopicon; Description: "Create a &desktop icon"; GroupDescription: "Icons:"
Name: starticon; Description: "Create a &startmenu icon"; GroupDescription: "Icons:"


[Icons]
Name: "{commonprograms}\KST"; Filename: "{app}\\KST.exe"; Tasks: starticon
Name: "{commondesktop}\KST"; Filename: "{app}\\KST.exe"; Tasks: desktopicon


[Files]
Source: "..\publish\*"; Excludes: "*.pdb"; DestDir: "{app}"; Flags: overwritereadonly replacesameversion recursesubdirs createallsubdirs touch ignoreversion
Source: "readme.txt"; DestDir: "{app}";

[Run]
Filename: "{app}\KST.exe"; Description: "Launch KST"; Flags: postinstall nowait




[Setup]
UseSetupLdr=yes
DisableProgramGroupPage=yes
DiskSpanning=no
AppVersion={#ApplicationVersion}
VersionInfoProductTextVersion={#ApplicationVersion}
PrivilegesRequired=admin
DisableWelcomePage=Yes
ArchitecturesInstallIn64BitMode=x64
AlwaysShowDirOnReadyPage=Yes
DisableDirPage=No
OutputBaseFilename=KSTInstaller
InfoAfterFile=readme.txt


[UninstallDelete]
Type: filesandordirs; Name: {app}

[Languages]
Name: eng; MessagesFile: compiler:Default.isl

[Code]
function IsRegularUser(): Boolean;
begin
Result := not (IsAdminLoggedOn or IsPowerUserLoggedOn);
end;

function DefDirRoot(Param: String): String;
begin
if IsRegularUser then
Result := ExpandConstant('{localappdata}')
else
Result := ExpandConstant('{pf}')
end;

