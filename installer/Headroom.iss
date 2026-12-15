; Instalador do Headroom (Inno Setup 6).
; Gerado por build\publish.ps1, que passa /DPublishDir=<pasta do dotnet publish>.
;
; O instalador leva o app em pasta (self-contained, ReadyToRun), não o Headroom.exe portátil de arquivo único:
; sem descompactar tudo a cada abertura, o app abre mais rápido e usa menos memória.

#define AppName "Headroom"
#ifndef AppVersion
  #define AppVersion "1.1.0"
#endif
#define AppPublisher "Headroom"
#define AppExe "Headroom.exe"
#ifndef PublishDir
  #define PublishDir "..\artifacts\app"
#endif

[Setup]
AppId={{6E1E3D0A-9B8B-4C5E-9D1A-3C7B2F4A8E10}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
OutputBaseFilename=Headroom-Setup-{#AppVersion}
SetupIconFile=..\src\Headroom.App\Assets\headroom.ico
UninstallDisplayIcon={app}\{#AppExe}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; O app roda como asInvoker; o instalador precisa de admin só para gravar em Arquivos de Programas.
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=commandline dialog
MinVersion=10.0.17763
; Se o Headroom estiver aberto, o [Code] abaixo pede para ele sair; o que sobrar o Windows fecha.
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "brazilianportuguese"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; Remove as tarefas agendadas criadas pelo app (se existirem).
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""Headroom\Limpeza agendada"" /F"; Flags: runhidden; RunOnceId: "DelCleanupTask"
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""Headroom\Alerta de espaço livre"" /F"; Flags: runhidden; RunOnceId: "DelSpaceTask"

[Code]
const
  EVENT_MODIFY_STATE = $0002;

function OpenEvent(dwDesiredAccess: DWORD; bInheritHandle: BOOL; lpName: string): THandle;
  external 'OpenEventW@kernel32.dll stdcall';
function SetEvent(hEvent: THandle): BOOL;
  external 'SetEvent@kernel32.dll stdcall';
function ResetEvent(hEvent: THandle): BOOL;
  external 'ResetEvent@kernel32.dll stdcall';
function CloseHandle(hObject: THandle): BOOL;
  external 'CloseHandle@kernel32.dll stdcall';

{ Pede para o Headroom aberto (janela ou monitor na bandeja) sair: cada processo escuta o evento Local\Headroom.Sair. }
procedure CloseRunningHeadroom();
var
  Handle: THandle;
begin
  Handle := OpenEvent(EVENT_MODIFY_STATE, False, 'Local\Headroom.Sair');
  if Handle <> 0 then
  begin
    SetEvent(Handle);
    Sleep(2000);
    ResetEvent(Handle);
    CloseHandle(Handle);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  CloseRunningHeadroom();
  Result := '';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    CloseRunningHeadroom();
    { Monitor na bandeja: tira a entrada "iniciar com o Windows" criada pelo app. }
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Headroom (monitor)');
  end;
end;
