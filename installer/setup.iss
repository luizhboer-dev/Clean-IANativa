; Clean IA Nativo - Installer Script
; Inno Setup 6

[Setup]
AppId={{B7E3A1F0-4D2C-4E8F-9A1B-3C5D7E9F0A2B}
AppName=Clean IA Nativo
AppVersion=1.0
AppPublisher=Clean Software
DefaultDirName={autopf}\Clean IA Nativo
DefaultGroupName=Clean IA Nativo
UninstallDisplayIcon={app}\Clean IA Nativo.exe
OutputDir=C:\Clean Emulador
OutputBaseFilename=Clean-IA-Nativo-Setup
Compression=lzma2/ultra64
SolidCompression=yes
ArchitecturesAllowed=x64
WizardStyle=modern
SetupIconFile=C:\Clean Emulador\Clean IA Nativo - Installer\app.ico
DisableProgramGroupPage=yes
PrivilegesRequired=admin
MinVersion=10.0

[Languages]
Name: "brazilianportuguese"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"

[Tasks]
Name: "desktopicon"; Description: "Criar atalho na Area de Trabalho"; GroupDescription: "Atalhos:"

[Files]
; App principal
Source: "C:\Clean Emulador\Clean IA Nativo - Pacote\App\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

; Modelos IA
Source: "C:\Clean Emulador\Clean IA Nativo - Pacote\Modelos IA\*"; DestDir: "{app}\Modelos IA"; Flags: ignoreversion

[Icons]
Name: "{group}\Clean IA Nativo"; Filename: "{app}\Clean IA Nativo.exe"
Name: "{group}\Desinstalar Clean IA Nativo"; Filename: "{uninstallexe}"
Name: "{autodesktop}\Clean IA Nativo"; Filename: "{app}\Clean IA Nativo.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Clean IA Nativo.exe"; Description: "Iniciar Clean IA Nativo"; Flags: nowait postinstall skipifsilent shellexec
