; VeriCopy インストーラー (Inno Setup 6)
; ビルド: installer\build-installer.ps1  (dist\VeriCopy.exe / dist\vcopy.exe を同梱)

#define AppName "VeriCopy"
#define AppVersion GetVersionNumbersString(AddBackslash(SourcePath) + "..\dist\VeriCopy.exe")
#define AppVersion3 Copy(AppVersion, 1, RPos(".", AppVersion) - 1)
#define AppExe "VeriCopy.exe"

[Setup]
AppId={{6F1C2B7E-3A9D-4E58-9B1A-5C2E8D0F4A73}
AppName={#AppName}
AppVersion={#AppVersion3}
AppVerName={#AppName} {#AppVersion3}
AppPublisher={#AppName}
VersionInfoVersion={#AppVersion}
VersionInfoDescription={#AppName} セットアップ
; 既定は C:\Program Files\VeriCopy (すべてのユーザー、要管理者)。ダイアログで「自分だけ」(管理者権限不要) も選べる
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName} {#AppVersion3}
SetupIconFile=..\src\Gui\Assets\VeriCopy.ico
OutputDir=..\dist
OutputBaseFilename=VeriCopy-{#AppVersion3}-Setup
Compression=lzma2/ultra64
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
WizardStyle=modern
ChangesEnvironment=yes
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"

[Tasks]
Name: "contextmenu"; Description: "エクスプローラーの右クリックメニューに登録する (「VeriCopy でコピー...」「VeriCopy でここに貼り付け」)"
Name: "desktopicon"; Description: "デスクトップにショートカットを作成する"; Flags: unchecked
Name: "addpath"; Description: "コマンドライン版 vcopy を PATH に追加する (どこからでも vcopy コマンドを使えるようにする)"; Flags: unchecked

[Files]
Source: "..\dist\VeriCopy.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\dist\vcopy.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
; 右クリックメニューは HKCU に登録するため、管理者として昇格していても元のユーザーとして実行する
Filename: "{app}\{#AppExe}"; Parameters: "--register-context-menu"; StatusMsg: "右クリックメニューに登録しています..."; Tasks: contextmenu; Flags: runhidden waituntilterminated runasoriginaluser
Filename: "{app}\{#AppExe}"; Description: "{#AppName} を起動する"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Code]
const
  MenuKey = 'Software\Classes\*\shell\VeriCopy.Copy\command';
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  RunValue = 'VeriCopyDefaultCopy';   // src\Gui\DefaultCopy.cs と同じ名前

var
  DefaultCopyWasOn: Boolean;

// 「Windows の標準コピーを VeriCopy にする」がこのフォルダの exe で有効か
function DefaultCopyPointsHere: Boolean;
var
  s: String;
begin
  Result := RegQueryStringValue(HKCU, RunKey, RunValue, s) and
            (Pos(Lowercase(ExpandConstant('{app}\{#AppExe}')), Lowercase(s)) > 0);
end;

function MenuPointsHere: Boolean;
var
  s: String;
begin
  Result := RegQueryStringValue(HKCU, MenuKey, '', s) and
            (Pos(Lowercase(ExpandConstant('{app}\{#AppExe}')), Lowercase(s)) > 0);
end;

// ---------------------------------------------------------------- PATH (ユーザー単位なら HKCU、全ユーザーなら HKLM)

function EnvRoot: Integer;
begin
  if IsAdminInstallMode then Result := HKLM else Result := HKCU;
end;

function EnvKey: String;
begin
  if IsAdminInstallMode then Result := 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment'
  else Result := 'Environment';
end;

function PathHas(const Path, Dir: String): Boolean;
begin
  Result := Pos(';' + Lowercase(Dir) + ';', ';' + Lowercase(Path) + ';') > 0;
end;

procedure AddToPath(const Dir: String);
var
  p: String;
begin
  if not RegQueryStringValue(EnvRoot, EnvKey, 'Path', p) then p := '';
  if PathHas(p, Dir) then Exit;
  if (p <> '') and (p[Length(p)] <> ';') then p := p + ';';
  RegWriteExpandStringValue(EnvRoot, EnvKey, 'Path', p + Dir);
end;

procedure RemoveFromPath(const Dir: String);
var
  p: String;
  i: Integer;
begin
  if not RegQueryStringValue(EnvRoot, EnvKey, 'Path', p) then Exit;
  p := ';' + p + ';';
  i := Pos(';' + Lowercase(Dir) + ';', Lowercase(p));
  if i = 0 then Exit;
  Delete(p, i, Length(Dir) + 1);
  p := Copy(p, 2, Length(p) - 2);
  RegWriteExpandStringValue(EnvRoot, EnvKey, 'Path', p);
end;

// ---------------------------------------------------------------- 別の場所の旧インストールを削除

const
  UninstKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{6F1C2B7E-3A9D-4E58-9B1A-5C2E8D0F4A73}_is1';

function NormDir(const s: String): String;
begin
  Result := Lowercase(RemoveBackslashUnlessRoot(Trim(RemoveQuotes(s))));
end;

// 全ユーザー (HKLM) と自分だけ (HKCU) の両方に、旧インストールの記録がありうる
function UninstallIfElsewhere(Root: Integer; const NewDir: String): String;
var
  loc, uninst: String;
  code, i: Integer;
begin
  Result := '';
  if not RegQueryStringValue(Root, UninstKey, 'InstallLocation', loc) then Exit;
  if not RegQueryStringValue(Root, UninstKey, 'UninstallString', uninst) then Exit;
  if NormDir(loc) = NormDir(NewDir) then Exit;   // 同じ場所: そのまま上書き更新
  uninst := RemoveQuotes(uninst);
  if not FileExists(uninst) then
  begin
    // 本体が消えて記録だけ残っている: 記録を消す
    RegDeleteKeyIncludingSubkeys(Root, UninstKey);
    Exit;
  end;
  Log('別の場所の旧インストールをアンインストールします: ' + loc);
  // ShellExec: 旧インストールが管理者権限の場所なら、アンインストーラーが自分で昇格を求める
  if not ShellExec('', uninst, '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART', '', SW_HIDE, ewWaitUntilTerminated, code) then
  begin
    Result := RemoveBackslashUnlessRoot(Trim(RemoveQuotes(loc)));
    Exit;
  end;
  // アンインストーラーは一時フォルダに自分を複製して続きを行うため、記録が消えるまで待つ (最大60秒)
  for i := 1 to 120 do
  begin
    if not RegKeyExists(Root, UninstKey) then Exit;
    Sleep(500);
  end;
  Result := RemoveBackslashUnlessRoot(Trim(RemoveQuotes(loc)));
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  failed, f: String;
  newDir: String;
  code: Integer;
begin
  Result := '';
  // 標準コピーの常駐が exe を使っているため、更新の前に止める (完了後に CurStepChanged で再開)
  DefaultCopyWasOn := RegValueExists(HKCU, RunKey, RunValue);
  if DefaultCopyPointsHere and FileExists(ExpandConstant('{app}\{#AppExe}')) then
    ExecAsOriginalUser(ExpandConstant('{app}\{#AppExe}'), '--stop-agent', '', SW_HIDE, ewWaitUntilTerminated, code);
  newDir := ExpandConstant('{app}');
  failed := '';
  if IsWin64 then
  begin
    f := UninstallIfElsewhere(HKLM64, newDir); if f <> '' then failed := failed + #13#10 + f;
  end;
  f := UninstallIfElsewhere(HKLM32, newDir); if f <> '' then failed := failed + #13#10 + f;
  f := UninstallIfElsewhere(HKCU, newDir); if f <> '' then failed := failed + #13#10 + f;
  if failed <> '' then
    SuppressibleMsgBox('前回インストールした VeriCopy を自動でアンインストールできませんでした:' + failed + #13#10#13#10 +
      'インストールは続行します。古い方は「設定」→「アプリ」から手動でアンインストールしてください。',
      mbInformation, MB_OK, IDOK);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  code: Integer;
begin
  // 有効だった場合だけ、新しい exe で登録し直して常駐を再開する
  if (CurStep = ssPostInstall) and DefaultCopyWasOn then
    ExecAsOriginalUser(ExpandConstant('{app}\{#AppExe}'), '--enable-default-copy', '', SW_HIDE, ewWaitUntilTerminated, code);
  if (CurStep = ssPostInstall) and WizardIsTaskSelected('addpath') then
    AddToPath(ExpandConstant('{app}'));
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  code: Integer;
begin
  // 右クリックメニューがこのフォルダの exe を指している場合だけ解除 (別の場所の VeriCopy の登録は残す)。
  // [UninstallRun] の Check はインストール時に評価されるため、ここ (アンインストール時、ファイル削除前) で判定する。
  if (CurUninstallStep = usUninstall) and MenuPointsHere then
    Exec(ExpandConstant('{app}\{#AppExe}'), '--unregister-context-menu', '', SW_HIDE, ewWaitUntilTerminated, code);
  if (CurUninstallStep = usUninstall) and DefaultCopyPointsHere then
    Exec(ExpandConstant('{app}\{#AppExe}'), '--disable-default-copy', '', SW_HIDE, ewWaitUntilTerminated, code);
  if CurUninstallStep = usPostUninstall then
    RemoveFromPath(ExpandConstant('{app}'));
end;
