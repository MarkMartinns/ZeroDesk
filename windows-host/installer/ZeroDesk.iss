; ZeroDesk Windows Installer (Inno Setup 6)
; Instala tudo pronto: ZeroDeskHost.exe + cloudflared.exe (Túnel 4G/CGNAT) + Serviço SYSTEM + Firewall.
; Compilar: iscc /DAppVersion=1.1.11 /DDistDir=..\..\dist ZeroDesk.iss

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef DistDir
  #define DistDir "..\..\dist"
#endif

[Setup]
AppId={{8F2B6C1E-5D44-4C0A-9B7E-2A6D0E5F7C31}
AppName=ZeroDesk
AppVersion={#AppVersion}
AppVerName=ZeroDesk {#AppVersion}
AppPublisher=Mark Martins (@MarkMartinns)
AppPublisherURL=https://github.com/MarkMartinns/ZeroDesk
AppSupportURL=https://github.com/MarkMartinns/ZeroDesk/issues
DefaultDirName={autopf}\ZeroDesk
DefaultGroupName=ZeroDesk
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\ZeroDeskHost.exe
UninstallDisplayName=ZeroDesk
OutputDir={#DistDir}
OutputBaseFilename=ZeroDeskSetup
SetupIconFile=..\zerodesk.ico
Compression=lzma2/ultra64
SolidCompression=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern
CloseApplications=no
RestartApplications=no
VersionInfoVersion={#AppVersion}
VersionInfoCompany=Mark Martins (@MarkMartinns)
VersionInfoDescription=ZeroDesk Setup

[Languages]
Name: "brazilianportuguese"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"

[Tasks]
Name: "desktopicon"; Description: "Criar atalho na Área de Trabalho"; GroupDescription: "Atalhos:"

[Files]
Source: "{#DistDir}\ZeroDeskHost.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#DistDir}\cloudflared.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\ZeroDesk"; Filename: "{app}\ZeroDeskHost.exe"
Name: "{group}\Desinstalar ZeroDesk"; Filename: "{uninstallexe}"
Name: "{autodesktop}\ZeroDesk"; Filename: "{app}\ZeroDeskHost.exe"; Tasks: desktopicon

[Run]
; Regras de firewall (TCP 59000, UDP 59001/59002) para Wi-Fi Local e P2P
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""ZeroDesk"""; Flags: runhidden
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""ZeroDesk"" dir=in action=allow program=""{app}\ZeroDeskHost.exe"" enable=yes profile=any"; Flags: runhidden
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""ZeroDesk Cloudflared"" dir=out action=allow program=""{app}\cloudflared.exe"" enable=yes profile=any"; Flags: runhidden
; Instala e inicia o serviço SYSTEM (UAC + tela de bloqueio) com início automático no boot
Filename: "{app}\ZeroDeskHost.exe"; Parameters: "--install-service"; Flags: runhidden waituntilterminated
; Abre o painel ao finalizar
Filename: "{app}\ZeroDeskHost.exe"; Description: "Abrir o ZeroDesk agora"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{app}\ZeroDeskHost.exe"; Parameters: "--uninstall-service"; Flags: runhidden waituntilterminated; RunOnceId: "ZdSvc"
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM ZeroDeskHost.exe"; Flags: runhidden; RunOnceId: "ZdKill1"
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM cloudflared.exe"; Flags: runhidden; RunOnceId: "ZdKill2"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""ZeroDesk"""; Flags: runhidden; RunOnceId: "ZdFw1"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""ZeroDesk Cloudflared"""; Flags: runhidden; RunOnceId: "ZdFw2"

[Code]
procedure StopRunningZeroDesk;
var
  rc: Integer;
begin
  Exec(ExpandConstant('{sys}\sc.exe'), 'stop ZeroDeskService', '', SW_HIDE, ewWaitUntilTerminated, rc);
  Sleep(1200);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM ZeroDeskHost.exe', '', SW_HIDE, ewWaitUntilTerminated, rc);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM cloudflared.exe', '', SW_HIDE, ewWaitUntilTerminated, rc);
  Sleep(600);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopRunningZeroDesk;
  Result := '';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    StopRunningZeroDesk;
end;
