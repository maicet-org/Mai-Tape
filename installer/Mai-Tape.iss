; Script de Inno Setup 6 para Mai-Tape
#define AppName "Mai-Tape"
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#define AppPublisher "Mai-Tape"
#define AppURL "https://github.com/maicet-org/Mai-Tape"
#define AppExeName "Mai-Tape.exe"
#ifndef PublishDir
  #define PublishDir "..\dist\Mai-Tape-1.0.0-win-x64\app"
#endif

[Setup]
AppId={{7B2E4E9A-4D5D-4F12-9C7C-3E8A6A4E1001}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}/issues
AppUpdatesURL={#AppURL}/releases
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
UsePreviousAppDir=yes
UsePreviousTasks=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\dist
OutputBaseFilename=Mai-Tape-Setup-{#AppVersion}
SetupIconFile=..\Mai-Tape\Assets\MaiTape.ico
UninstallDisplayIcon={app}\{#AppExeName}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
AppMutex=Local\MaiTape_SingleInstance_Mutex
CloseApplications=force
RestartApplications=no

[Languages]
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"

[Tasks]
Name: "desktopicon"; Description: "Crear un acceso directo en el Escritorio"; GroupDescription: "Opciones adicionales:"
Name: "startup"; Description: "Iniciar Mai-Tape minimizado con Windows"; GroupDescription: "Opciones adicionales:"; Flags: unchecked
Name: "installffmpeg"; Description: "Instalar FFmpeg y agregarlo al PATH del usuario (para comprimir clips para Discord)"; GroupDescription: "Dependencias opcionales:"; Check: ShouldOfferFfmpegInstall

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "install-ffmpeg.ps1"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Mai-Tape"; ValueData: """{app}\{#AppExeName}"" --minimized"; Flags: uninsdeletevalue; Tasks: startup

[Run]
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\install-ffmpeg.ps1"""; StatusMsg: "Descargando e instalando FFmpeg..."; Flags: runhidden waituntilterminated; Tasks: installffmpeg
Filename: "{app}\{#AppExeName}"; Description: "Ejecutar {#AppName}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\{#AppExeName}"; Flags: nowait skipifnotsilent; Check: ShouldRelaunchSilent

[Code]
function FileInPath(FileName: string): Boolean;
var
  EnvPath, Part, Candidate: string;
  P: Integer;
begin
  Result := False;
  EnvPath := GetEnv('PATH');
  while EnvPath <> '' do
  begin
    P := Pos(';', EnvPath);
    if P > 0 then
    begin
      Part := Trim(Copy(EnvPath, 1, P - 1));
      Delete(EnvPath, 1, P);
    end
    else
    begin
      Part := Trim(EnvPath);
      EnvPath := '';
    end;
    if Part <> '' then
    begin
      Candidate := AddBackslash(Part) + FileName;
      if FileExists(Candidate) then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;
end;

function IsFfmpegAlreadyInstalled(): Boolean;
begin
  Result := FileInPath('ffmpeg.exe')
    or FileExists(ExpandConstant('{localappdata}\Programs\FFmpeg\bin\ffmpeg.exe'))
    or FileExists(ExpandConstant('{localappdata}\Microsoft\WinGet\Links\ffmpeg.exe'))
    or FileExists('C:\ffmpeg\bin\ffmpeg.exe')
    or FileExists('C:\Program Files\ffmpeg\bin\ffmpeg.exe');
end;

function ShouldOfferFfmpegInstall(): Boolean;
begin
  Result := (not WizardSilent) and (not IsFfmpegAlreadyInstalled);
end;

function ShouldRelaunchSilent(): Boolean;
begin
  Result := ExpandConstant('{param:RELAUNCH|0}') = '1';
end;
