#define AppName "H-Orchestra Code Studio"
#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif
#define AppFileVersion "0.1.0.0"
[Setup]
AppId={{E76F0F2C-A2B7-4C4D-BB8E-AB4DAD4B7921}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=H-Orchestra
AppPublisherURL=https://github.com/AlexGU17/my-windows
AppSupportURL=https://github.com/AlexGU17/my-windows/issues
DefaultDirName={autopf}\H-Orchestra Code Studio
DefaultGroupName=H-Orchestra Code Studio
DisableProgramGroupPage=yes
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\HOrchestra.CodeStudio.exe
OutputDir=..\out\package
OutputBaseFilename=H-Orchestra-Code-Studio-{#AppVersion}-x64
VersionInfoCompany=H-Orchestra
VersionInfoProductName={#AppName}
VersionInfoProductVersion={#AppFileVersion}
VersionInfoVersion={#AppFileVersion}
VersionInfoDescription={#AppName} installer
VersionInfoCopyright=H-Orchestra
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
MinVersion=10.0.19042
PrivilegesRequired=admin
Uninstallable=yes
CloseApplications=yes
RestartApplications=no
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
ChangesAssociations=no
ChangesEnvironment=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; GroupDescription: "Дополнительные ярлыки:"; Flags: unchecked

[Files]
; Prerequisite is embedded in the setup but installed only when required.
Source: "..\out\prereq\ndp481.exe"; DestDir: "{tmp}"; DestName: "ndp481.exe"; Flags: dontcopy
Source: "..\out\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "enable-appcontainer-nul.ps1"; DestDir: "{app}\tools"; Flags: ignoreversion; AfterInstall: ConfigureAppContainerNul

[Icons]
Name: "{group}\H-Orchestra Code Studio"; Filename: "{app}\HOrchestra.CodeStudio.exe"
Name: "{autodesktop}\H-Orchestra Code Studio"; Filename: "{app}\HOrchestra.CodeStudio.exe"; Tasks: desktopicon
Name: "{group}\Удалить H-Orchestra Code Studio"; Filename: "{uninstallexe}"

[Registry]
Root: HKLM64; Subkey: "Software\H-Orchestra\CodeStudio"; ValueType: string; ValueName: "InstallPath"; ValueData: "{app}"; Flags: uninsdeletevalue
Root: HKLM64; Subkey: "Software\H-Orchestra\CodeStudio"; ValueType: string; ValueName: "AppVersion"; ValueData: "{#AppVersion}"; Flags: uninsdeletevalue

[Run]
Filename: "{app}\HOrchestra.CodeStudio.exe"; Description: "Запустить H-Orchestra Code Studio"; Flags: postinstall nowait skipifsilent runasoriginaluser

[UninstallRun]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File ""{app}\tools\enable-appcontainer-nul.ps1"" -RemoveTask"; Flags: runhidden waituntilterminated

[Code]
const
  DotNet481MinimumRelease = 533320;

function GetDotNetRelease: Cardinal;
var
  ReleaseValue: Cardinal;
begin
  Result := 0;
  if RegQueryDWordValue(HKLM64,
       'SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full',
       'Release', ReleaseValue) then
    Result := ReleaseValue;
end;


procedure ConfigureAppContainerNul;
var
  ResultCode: Integer;
  ScriptPath: String;
  PowerShellPath: String;
  Parameters: String;
begin
  ScriptPath := ExpandConstant('{app}\tools\enable-appcontainer-nul.ps1');
  PowerShellPath := ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe');
  Parameters := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + ScriptPath + '" -InstallTask';
  if not Exec(PowerShellPath, Parameters, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    RaiseException('Не удалось запустить настройку AppContainer NUL: ' + SysErrorMessage(ResultCode));
  if ResultCode <> 0 then
    RaiseException('Не удалось настроить доступ AppContainer к Windows NUL. Код: ' + IntToStr(ResultCode));
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
  InstallerPath: String;
begin
  Result := '';
  NeedsRestart := False;

  if GetDotNetRelease >= DotNet481MinimumRelease then
    Exit;

  ExtractTemporaryFile('ndp481.exe');
  InstallerPath := ExpandConstant('{tmp}\ndp481.exe');

  if not Exec(InstallerPath, '/q /norestart', '', SW_HIDE,
       ewWaitUntilTerminated, ResultCode) then
  begin
    Result := '.NET Framework 4.8.1 installer could not be started. ' +
      SysErrorMessage(ResultCode);
    Exit;
  end;

  if (ResultCode = 3010) or (ResultCode = 1641) then
  begin
    NeedsRestart := True;
    Result := '.NET Framework 4.8.1 requires a Windows restart. Restart Windows, then run this setup again.';
    Exit;
  end;

  if ResultCode <> 0 then
  begin
    Result := '.NET Framework 4.8.1 installation failed. Exit code: ' +
      IntToStr(ResultCode);
    Exit;
  end;

  if GetDotNetRelease < DotNet481MinimumRelease then
    Result := '.NET Framework 4.8.1 was not detected after prerequisite installation. Setup was stopped.';
end;
