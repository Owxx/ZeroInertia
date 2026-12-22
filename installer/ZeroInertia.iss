; Zero Inertia installer (Inno Setup 6). Built by scripts\Build-Release.ps1, which passes AppVersion and StageDir.
#ifndef AppVersion
  #error Pass /DAppVersion=<version>. Run scripts\Build-Release.ps1 instead of compiling this file directly.
#endif
#ifndef StageDir
  #error Pass /DStageDir=<folder with the release files>.
#endif

[Setup]
; Never change AppId: Windows uses it to find the installed copy when it updates or removes the app.
AppId={{A27EC2DA-48F6-4BF4-8C0C-0EFD8D6C0F50}
AppName=Zero Inertia
AppVersion={#AppVersion}
AppVerName=Zero Inertia {#AppVersion}
AppPublisher=Zero Inertia
VersionInfoVersion={#AppVersion}
VersionInfoDescription=Zero Inertia Setup
VersionInfoProductName=Zero Inertia
; The app can restart itself as Administrator, so its files must be in a folder that normal programs cannot change.
PrivilegesRequired=admin
DefaultDirName={autopf}\Zero Inertia
DisableDirPage=yes
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
; Closing the window can leave the app in the tray, so Setup asks the user to exit it instead of closing it.
AppMutex=Local\ZeroInertia_SingleInstance_v1
CloseApplications=no
SetupMutex=ZeroInertiaSetup
SetupIconFile=..\SystemOptimizer\icon.ico
UninstallDisplayIcon={app}\ZeroInertia.exe
UninstallDisplayName=Zero Inertia
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
OutputBaseFilename=ZeroInertia-v{#AppVersion}-setup

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "tr"; MessagesFile: "compiler:Languages\Turkish.isl"

[CustomMessages]
en.KeepsTweaks=Windows settings changed with Zero Inertia stay as they are after removal.%n%nTo undo them, choose No, open Zero Inertia and use "Revert All Tweaks" in Settings first.%n%nRemove Zero Inertia now?
tr.KeepsTweaks=Zero Inertia ile değiştirilen Windows ayarları, uygulama kaldırılınca olduğu gibi kalır.%n%nGeri almak istersen Hayır'ı seç, Zero Inertia'yı aç ve önce Settings sayfasındaki "Revert All Tweaks" düğmesini kullan.%n%nZero Inertia şimdi kaldırılsın mı?

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#StageDir}\ZeroInertia.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\ZeroInertiaModule.psm1"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\RELEASE_NOTES.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\SECURITY.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Zero Inertia"; Filename: "{app}\ZeroInertia.exe"
Name: "{autodesktop}\Zero Inertia"; Filename: "{app}\ZeroInertia.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\ZeroInertia.exe"; Description: "{cm:LaunchProgram,Zero Inertia}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Code]
// The recovery records in the user's profile are kept too, so a later install can still undo the changes.
function InitializeUninstall(): Boolean;
begin
  Result := UninstallSilent or (MsgBox(CustomMessage('KeepsTweaks'), mbConfirmation, MB_YESNO) = IDYES);
end;
