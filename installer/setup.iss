; TIF編集 インストーラー (Inno Setup 6)
; build.ps1 から /DAppVersion=x.y.z を渡して作る
#define AppName "TIF編集"
#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#define AppExe "TifEdit.exe"
#define ProgId "TifEdit.tif"

[Setup]
AppId={{7C3B2E91-4A6D-4F1B-9E25-1D8A6B0C4F37}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
DefaultDirName={localappdata}\Programs\TifEdit
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputDir=..\dist
OutputBaseFilename=TifEdit_Setup_{#AppVersion}
SetupIconFile=..\assets\app.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
ChangesAssociations=yes

[Languages]
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"

[Tasks]
Name: "desktopicon"; Description: "デスクトップにショートカットを作成する"; GroupDescription: "ショートカット:"
Name: "fileassoc"; Description: "TIFファイル（.tif / .tiff）を「プログラムから開く」に TIF編集 を追加する"; GroupDescription: "ファイルの関連付け:"

[Files]
Source: "..\dist\TifEdit\TifEdit.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\dist\TifEdit\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\dist\TifEdit\操作説明.md"; DestDir: "{app}"; Flags: ignoreversion
; 設定（新しい版の確認先）は、上書きインストールでは書き換えない
Source: "..\dist\TifEdit\TifEdit.settings.json"; DestDir: "{app}"; Flags: onlyifdoesntexist uninsneveruninstall

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\{#AppName} 操作説明"; Filename: "{app}\操作説明.md"
Name: "{group}\{#AppName} をアンインストール"; Filename: "{uninstallexe}"
Name: "{userdesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
; ファイルの種類（TIF編集で開く）
Root: HKA; Subkey: "Software\Classes\{#ProgId}"; ValueType: string; ValueName: ""; ValueData: "TIF画像"; Flags: uninsdeletekey; Tasks: fileassoc
Root: HKA; Subkey: "Software\Classes\{#ProgId}\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"",0"; Tasks: fileassoc
Root: HKA; Subkey: "Software\Classes\{#ProgId}\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" ""%1"""; Tasks: fileassoc
; 「プログラムから開く」の候補に入れる
Root: HKA; Subkey: "Software\Classes\.tif\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: fileassoc
Root: HKA; Subkey: "Software\Classes\.tiff\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: fileassoc
Root: HKA; Subkey: "Software\Classes\Applications\{#AppExe}"; ValueType: string; ValueName: "FriendlyAppName"; ValueData: "{#AppName}"; Flags: uninsdeletekey; Tasks: fileassoc
Root: HKA; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".tif"; ValueData: ""; Tasks: fileassoc
Root: HKA; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".tiff"; ValueData: ""; Tasks: fileassoc
Root: HKA; Subkey: "Software\Classes\Applications\{#AppExe}\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" ""%1"""; Tasks: fileassoc
; Windows の「既定のアプリ」設定に表示する
Root: HKA; Subkey: "Software\TifEdit\Capabilities"; ValueType: string; ValueName: "ApplicationName"; ValueData: "{#AppName}"; Flags: uninsdeletekey; Tasks: fileassoc
Root: HKA; Subkey: "Software\TifEdit\Capabilities"; ValueType: string; ValueName: "ApplicationDescription"; ValueData: "スキャンしたTIFの汚れ取りと、個人情報・社外秘の白消し"; Tasks: fileassoc
Root: HKA; Subkey: "Software\TifEdit\Capabilities\FileAssociations"; ValueType: string; ValueName: ".tif"; ValueData: "{#ProgId}"; Tasks: fileassoc
Root: HKA; Subkey: "Software\TifEdit\Capabilities\FileAssociations"; ValueType: string; ValueName: ".tiff"; ValueData: "{#ProgId}"; Tasks: fileassoc
Root: HKA; Subkey: "Software\RegisteredApplications"; ValueType: string; ValueName: "{#AppName}"; ValueData: "Software\TifEdit\Capabilities"; Flags: uninsdeletevalue; Tasks: fileassoc

[Run]
Filename: "{app}\{#AppExe}"; Description: "今すぐ起動する"; Flags: nowait postinstall skipifsilent
Filename: "ms-settings:defaultapps?registeredAppUser={#AppName}"; Description: "既定のアプリの設定を開く（TIFを開くアプリを TIF編集 にする）"; Flags: shellexec nowait postinstall skipifsilent unchecked; Tasks: fileassoc

[UninstallDelete]
; 作業用の一時ファイルとログ
Type: filesandordirs; Name: "{localappdata}\TifEdit"
