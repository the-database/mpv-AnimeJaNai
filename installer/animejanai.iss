; AnimeJaNai setup installer (Inno Setup 6).
;
; Wraps the slim core tree the package builder produces (the same tree that
; ships as the portable .7z) into a per-user Windows installer. Built in CI by
; deploy.yml:
;   ISCC.exe installer\animejanai.iss /DAppVersion=<ver> /DSourceDir=<tree>
;
; PER-USER, NO ADMIN, by necessity: the app writes into its own folder at
; runtime (TensorRT engines build into animejanai\onnx, the updater/Manager
; extract component packs and self-update in place, mpv.net writes its config
; under portable_config). A Program Files install would break those writes for
; a standard user, so the default location is %LOCALAPPDATA%\Programs.
;
; Components (TensorRT runtime + the GPU's kernels, RIFE models) are NOT
; bundled - they download post-install via AnimeJaNaiUpdater.exe, GPU-matched,
; keeping the installer small (~150 MB). A failed download is non-fatal: the
; player still runs (DirectML is in the core; NVIDIA falls back to unfiltered)
; and the Manager's first-run dialog re-offers the same install.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef SourceDir
  #error Define SourceDir (the built slim tree) with /DSourceDir=...
#endif

; The player application is "mpv-AnimeJaNai" (AnimeJaNai alone is the upscaling
; model family; this is the mpv-based player that runs it).
#ifdef InstallerTest
  ; A lifecycle test must never share registration with a user's installation.
  #define AppName "mpv-AnimeJaNai Installer Test"
#else
  #define AppName "mpv-AnimeJaNai"
#endif
#define Publisher "the-database"
#define PlayerExe "mpvnet.exe"
#define ManagerExe "AnimeJaNaiManager.exe"
#define UpdaterExe "AnimeJaNaiUpdater.exe"

[Setup]
; AnimeJaNaiUpdater (SetupInstallLocations) reads both AppIds' uninstall entries
; (HKCU ...\Uninstall\<AppId>_is1) to tell this install from a copy of its folder;
; keep them in sync (tests/updater-regressions checks it).
#ifdef InstallerTest
AppId={{78315E8B-A449-4D53-940F-452A227D80AA}
#else
AppId={{8B2F4E1A-9C3D-4A7E-B5F6-AJANAI340MPV}
#endif
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#Publisher}
AppPublisherURL=https://github.com/the-database/mpv-upscale-2x_animejanai
WizardStyle=modern
; Per-user install: no elevation, lands in %LOCALAPPDATA%\Programs\AnimeJaNai,
; directory still changeable on the standard page.
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\{#PlayerExe}
UninstallDisplayName={#AppName} {#AppVersion}
OutputBaseFilename=mpv-AnimeJaNai-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
; Compress up to 4 LZMA2 blocks at once (the CI runner has 4 vCPUs): about 40% less build time
; for about 0.4% more setup size. Decompressing in Setup is unchanged.
LZMANumBlockThreads=4
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; Flags: unchecked
Name: "assocvideo"; Description: "Associate common &video file types with {#AppName}"

[Files]
; An addon install, including a downgrade to a normal build, must use the
; updater's transaction. A fresh normal install keeps the direct copy path.
Source: "{#SourceDir}\*"; DestDir: "{tmp}\ajn-staged"; Flags: recursesubdirs createallsubdirs ignoreversion; Check: UseTransaction
; The updater needs its own entry (not just the wildcard) so ExtractTemporaryFile
; can run it for GPU detection during the wizard; exclude it from the wildcard to
; avoid listing it twice.
Source: "{#SourceDir}\{#UpdaterExe}"; DestDir: "{app}"; Flags: ignoreversion; Check: DirectInstall

; User-owned files: write the shipped default only on a FRESH install; never clobber an
; existing user copy on a reinstall-over (mirrors the updater's manifest "user_preserve"
; deny-list in BuildMpvUpscale2xAnimeJaNai/Program.cs). Without onlyifdoesntexist the
; wildcard below would reset the user's profiles, keybindings, mpv settings, and mpv.net
; state (last-played video / window / volume) to the package defaults on every reinstall.
; Keep this list in sync with that manifest's user_preserve array.
Source: "{#SourceDir}\animejanai\animejanai.conf";       DestDir: "{app}\animejanai";       Flags: onlyifdoesntexist; Check: DirectInstall
Source: "{#SourceDir}\portable_config\mpv.conf";         DestDir: "{app}\portable_config";  Flags: onlyifdoesntexist; Check: DirectInstall
Source: "{#SourceDir}\portable_config\input.conf";       DestDir: "{app}\portable_config";  Flags: onlyifdoesntexist; Check: DirectInstall
Source: "{#SourceDir}\portable_config\saved-props.json"; DestDir: "{app}\portable_config";  Flags: onlyifdoesntexist; Check: DirectInstall
Source: "{#SourceDir}\portable_config\settings.xml";     DestDir: "{app}\portable_config";  Flags: onlyifdoesntexist; Check: DirectInstall

Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "{#UpdaterExe},animejanai\animejanai.conf,portable_config\mpv.conf,portable_config\input.conf,portable_config\saved-props.json,portable_config\settings.xml"; Flags: recursesubdirs createallsubdirs ignoreversion; Check: DirectInstall

#ifndef InstallerTest
[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#PlayerExe}"
; The companion tool keeps its own name ("AnimeJaNai Manager" - it manages the
; AnimeJaNai models/components), matching its window title.
Name: "{group}\AnimeJaNai Manager"; Filename: "{app}\{#ManagerExe}"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#PlayerExe}"; Tasks: desktopicon
#endif

; Per-user (HKCU) video file associations, gated on the assocvideo task. Registers
; an AnimeJaNai.mpv ProgID and adds it to each extension's Open-with list plus the
; per-user default. (Win10+ protects the *effective* default behind a UserChoice
; hash setup can't forge; this is the standard achievable registration - it makes
; AnimeJaNai available and the per-user fallback default.)
#ifndef InstallerTest
[Registry]
Root: HKCU; Subkey: "Software\Classes\AnimeJaNai.mpv"; ValueType: string; ValueName: ""; ValueData: "{#AppName} Video"; Flags: uninsdeletekey; Tasks: assocvideo
; FriendlyAppName is what the "Open with" / default-app picker shows, instead of
; the exe's own name ("mpvnet"). We don't rename the exe (it is mpv.net's binary).
Root: HKCU; Subkey: "Software\Classes\AnimeJaNai.mpv"; ValueType: string; ValueName: "FriendlyAppName"; ValueData: "{#AppName}"; Tasks: assocvideo
Root: HKCU; Subkey: "Software\Classes\AnimeJaNai.mpv\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\{#PlayerExe},0"; Tasks: assocvideo
Root: HKCU; Subkey: "Software\Classes\AnimeJaNai.mpv\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#PlayerExe}"" ""%1"""; Tasks: assocvideo
Root: HKCU; Subkey: "Software\Classes\AnimeJaNai.mpv\shell\open"; ValueType: string; ValueName: "FriendlyAppName"; ValueData: "{#AppName}"; Tasks: assocvideo
; One pair of entries per video extension: add the ProgID to the extension's
; Open-with list, and set it as the per-user default ProgID.
#define public Assoc(str Ext) \
  "Root: HKCU; Subkey: ""Software\Classes\" + Ext + "\OpenWithProgids""; ValueType: string; ValueName: ""AnimeJaNai.mpv""; ValueData: """"; Flags: uninsdeletevalue; Tasks: assocvideo" + NewLine + \
  "Root: HKCU; Subkey: ""Software\Classes\" + Ext + """; ValueType: string; ValueName: """"; ValueData: ""AnimeJaNai.mpv""; Flags: uninsdeletevalue; Tasks: assocvideo"
{#Assoc(".mkv")}
{#Assoc(".mp4")}
{#Assoc(".avi")}
{#Assoc(".mov")}
{#Assoc(".webm")}
{#Assoc(".m2ts")}
{#Assoc(".ts")}
{#Assoc(".wmv")}
{#Assoc(".flv")}
{#Assoc(".m4v")}
{#Assoc(".mpg")}
{#Assoc(".mpeg")}
{#Assoc(".ogv")}
{#Assoc(".3gp")}
{#Assoc(".mts")}
{#Assoc(".m2v")}
#endif

; First drop this install's ref in its pack store: the per-user one
; (%LOCALAPPDATA%\the-database\aji, shared with other apps), or the folder
; aji-runtime.conf beside aji-runtime.exe names (inside this install or one the
; user chose in AnimeJaNai Manager > Components > Storage; aji-runtime reads it).
; The TensorRT runtime no other installed app uses is removed with it. An
; install from before the store has no aji-runtime.exe; without it, or with the
; store's drive unplugged, the folder's deletion below leaves a dead ref that
; the store frees later anyway. A store inside the install goes with the folder.
; --app-path: the plain ref is dropped only while it names this install's player
; (the path the updater writes it with); a ref another copy of the player wrote
; is left alone (aji-runtime 0.3.0+, which this package ships).
[UninstallRun]
Filename: "{app}\aji-runtime.exe"; Parameters: "unref --app-id mpv-animejanai --app-path ""{app}\{#PlayerExe}"""; Flags: runhidden skipifdoesntexist waituntilterminated; RunOnceId: "mpv-animejanai-unref"

; Remove the whole per-user app folder on uninstall, including files created at
; runtime that the installer never tracked (built engines + timing caches in
; animejanai\onnx and animejanai\rife, downloaded component packs, components.json,
; logs, mpv.net state).
[UninstallDelete]
Type: filesandordirs; Name: "{app}"

[Code]
var
  CompPage: TInputOptionWizardPage;
  GpuName: String;
  HasNvidia: Boolean;  // an NVIDIA GPU TensorRT can use (compute capability 7.5+)
  NvidiaTooOld: String;  // NVIDIA GPUs too old for TensorRT, e.g. "NVIDIA GeForce GTX 1080 (compute 6.1)"
  TrtPacks: String;   // comma-separated, detected at wizard start (best-effort)
  TrtSize: String;    // TrtPacks' download size ("2.3 GB"), when known
  NativeGpu: Boolean; // an NVIDIA GPU that runs CUDA without TensorRT (RTX 30 and newer), where
                      // TensorRT is optional; otherwise CUDA needs it (RTX 20 / GTX 16 series)
  RifePack: String;
  TransactionalInstall: Boolean;
  TrtDeclineDir: String; // the folder ApplyTrtDecline read the declined mark from

function UseTransaction: Boolean;
begin
  Result := TransactionalInstall;
end;

function DirectInstall: Boolean;
begin
  Result := not TransactionalInstall;
end;

// Preserve the updater's actual diagnostic instead of replacing every failure
// (permissions, a damaged journal, a locked file) with a generic close-app hint.
function RunUpdater(ExePath, Params, WorkingDir: String): String;
var
  Output: TExecOutput;
  rc, i: Integer;
begin
  Result := '';
  if not ExecAndCaptureOutput(ExePath, Params, WorkingDir, SW_HIDE,
    ewWaitUntilTerminated, rc, Output) then
  begin
    Result := 'Could not start the updater: ' + SysErrorMessage(rc);
    Exit;
  end;
  if rc = 0 then Exit;
  Result := 'Updater exited with code ' + IntToStr(rc) + '.';
  for i := 0 to GetArrayLength(Output.StdOut) - 1 do
    Result := Result + #13#10 + Output.StdOut[i];
  for i := 0 to GetArrayLength(Output.StdErr) - 1 do
    Result := Result + #13#10 + Output.StdErr[i];
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
#ifdef EnableAddons
  TransactionalInstall := True;
#else
  TransactionalInstall := FileExists(ExpandConstant('{app}\addon-package.json'));
#endif
  Result := '';
  if TransactionalInstall then
  begin
    ExtractTemporaryFile('{#UpdaterExe}');
    Result := RunUpdater(ExpandConstant('{tmp}\{#UpdaterExe}'),
      '--check-install "' + ExpandConstant('{app}') + '"', ExpandConstant('{tmp}'));
  end;
end;

procedure SHChangeNotify(wEventId: Integer; uFlags: Cardinal; dwItem1, dwItem2: Cardinal);
  external 'SHChangeNotify@shell32.dll stdcall';

// Run AnimeJaNaiUpdater.exe --recommend (from the given exe path), capturing its
// KEY=value lines into the globals. Returns False if it could not be run.
function RunRecommend(ExePath: String): Boolean;
var
  TmpFile, Cmd: String;
  Lines: TArrayOfString;
  i, eq: Integer;
  key, val: String;
  rc: Integer;
begin
  Result := False;
  TmpFile := ExpandConstant('{tmp}\aji-recommend.txt');
  Cmd := '/C ""' + ExePath + '" --recommend > "' + TmpFile + '" 2>&1"';
  if not Exec(ExpandConstant('{cmd}'), Cmd, '', SW_HIDE, ewWaitUntilTerminated, rc) then
    Exit;
  if not LoadStringsFromFile(TmpFile, Lines) then
    Exit;
  for i := 0 to GetArrayLength(Lines) - 1 do
  begin
    eq := Pos('=', Lines[i]);
    if eq > 0 then
    begin
      key := Copy(Lines[i], 1, eq - 1);
      val := Copy(Lines[i], eq + 1, Length(Lines[i]) - eq);
      if key = 'NVIDIA' then HasNvidia := (val = '1')
      else if key = 'GPU' then GpuName := val
      else if key = 'NVIDIA_TOO_OLD' then NvidiaTooOld := val
      else if key = 'TRT_PACKS' then TrtPacks := val
      else if key = 'TRT_SIZE' then TrtSize := val
      else if key = 'NVIDIA_NATIVE' then NativeGpu := (val = '1')
      else if key = 'RIFE' then RifePack := val;
    end;
  end;
  Result := True;
end;

procedure InitializeWizard;
var
  ExePath, trtLabel: String;
begin
  GpuName := '';
  HasNvidia := False;
  NvidiaTooOld := '';
  TrtPacks := '';
  TrtSize := '';
  NativeGpu := False;
  RifePack := 'rife';

  ExtractTemporaryFile('{#UpdaterExe}');
  ExePath := ExpandConstant('{tmp}\{#UpdaterExe}');
#ifndef InstallerTest
  RunRecommend(ExePath);
#endif

  CompPage := CreateInputOptionPage(wpSelectTasks,
    'Components', 'Choose which AI components to install for your hardware.',
    'Selected components download after the core files are copied. You can change ' +
    'this any time from the AnimeJaNai Manager (Ctrl+E in the player).',
    False, False);

  // TensorRT: optional where the built-in CUDA kernels run (RTX 30 and newer; only custom models
  // they can't run need it) and unchecked by default there unless the install has it
  // (TensorRtDefault); required for CUDA on RTX 20 / GTX 16 series, and checked by default.
  if HasNvidia and NativeGpu then
  begin
    trtLabel := 'TensorRT engines (optional) - only needed for custom models the built-in CUDA kernels can''t run';
    if TrtSize <> '' then
      trtLabel := trtLabel + ' (~' + TrtSize + ')';
  end
  else if HasNvidia then
    trtLabel := 'TensorRT engines - required for NVIDIA upscaling on ' + GpuName +
                ' (RTX 20 / GTX 16 series); without it upscaling uses DirectML'
  else if NvidiaTooOld <> '' then
    trtLabel := 'TensorRT engines - need a GeForce RTX 20 / GTX 16 series or newer GPU; ' +
      NvidiaTooOld + ' upscales with the built-in DirectML engine'
  else
    trtLabel := 'TensorRT engines - require an NVIDIA GPU (your GPU uses the built-in DirectML engine)';
  CompPage.Add(trtLabel);
  CompPage.Add('RIFE frame interpolation models');

  // TensorRT is NVIDIA-only; non-NVIDIA machines use the built-in DirectML
  // engine (already in the core), so disable and uncheck it there. On RTX 30 and
  // newer it starts unchecked (an upgrade of an install that has it starts
  // checked). Unticking it on RTX 20 / GTX 16 series declines TensorRT (see
  // CurStepChanged); an upgrade of an install that declined it starts unticked
  // (ApplyTrtDecline).
  CompPage.Values[0] := HasNvidia and not NativeGpu;
  CompPage.CheckListBox.ItemEnabled[0] := HasNvidia;
#ifdef InstallerTest
  CompPage.Values[1] := False;
#else
  CompPage.Values[1] := True;
#endif
end;

// Path's text without whitespace (enough to look for keys in the updater's JSON files); False when
// it can't be read.
function ReadCompact(Path: String; var S: String): Boolean;
var
  A: AnsiString;
begin
  Result := LoadStringFromFile(Path, A);
  if not Result then
    Exit;
  S := String(A);
  StringChangeEx(S, ' ', '', True);
  StringChangeEx(S, #9, '', True);
  StringChangeEx(S, #13, '', True);
  StringChangeEx(S, #10, '', True);
end;

// Whether the install at Dir has TensorRT: in the install folder (recorded in its
// components.json, or its runtime DLL), or from the pack store.
function TensorRtInstalledIn(Dir: String): Boolean;
var
  S: String;
begin
  Result := True;
  if ReadCompact(Dir + '\components.json', S) and (Pos('"trt-runtime":', S) > 0) then
    Exit;
  if FileExists(Dir + '\animejanai\inference\nvinfer_11.dll') then
    Exit;
  if ReadCompact(Dir + '\animejanai\inference\aji-runtime.json', S) and (Pos('"trt":"', S) > 0) then
    Exit;
  Result := False;
end;

// Whether TensorRT was turned down in the install at Dir ("declined": ["tensorrt"] in its
// components.json: this box unticked before, or the Manager) and isn't installed there (the
// updater's TensorRtChoice.Declined). An upgrade then starts with the box unticked, and a silent
// upgrade doesn't install it; ticking the box installs it and takes the mark back.
function TrtDeclinedIn(Dir: String): Boolean;
var
  S, D: String;
  p: Integer;
begin
  Result := False;
  if not ReadCompact(Dir + '\components.json', S) then
    Exit;
  p := Pos('"declined":[', S);
  if p = 0 then
    Exit;
  D := Copy(S, p + 12, Length(S));
  p := Pos(']', D);
  if (p = 0) or (Pos('"tensorrt"', Lowercase(Copy(D, 1, p))) = 0) then
    Exit;
  Result := not TensorRtInstalledIn(Dir);
end;

// The TensorRT box's default for the install at Dir: on an NVIDIA GPU TensorRT can use, checked
// unless it was declined there; on RTX 30 and newer (NativeGpu), where it's optional, only when the
// install has it, so an upgrade keeps it and a fresh install leaves it out.
function TensorRtDefault(Dir: String): Boolean;
begin
  Result := HasNvidia and not TrtDeclinedIn(Dir) and ((not NativeGpu) or TensorRtInstalledIn(Dir));
end;

// Sets the TensorRT box to its default for the install folder (TensorRtDefault): unticked where the
// install being upgraded declined it, or on RTX 30 and newer where it doesn't have TensorRT. When the
// Components page is shown (the folder is chosen by then), and at ssInstall for a silent run, which
// shows no pages. Once per folder, so the user's own tick stands.
procedure ApplyTrtDecline;
begin
  if TrtDeclineDir = ExpandConstant('{app}') then
    Exit;
  TrtDeclineDir := ExpandConstant('{app}');
  if HasNvidia then
    CompPage.Values[0] := TensorRtDefault(TrtDeclineDir);
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = CompPage.ID then
    ApplyTrtDecline;
end;

// Install the comma-separated packs in CSV via the installed updater. Updates the
// visible status label per pack (downloads are large). Returns the count that failed.
function InstallPacks(Csv: String): Integer;
var
  ExePath, pack: String;
  comma, rc: Integer;
begin
  Result := 0;
  ExePath := ExpandConstant('{app}\{#UpdaterExe}');
  Csv := Trim(Csv);
  while Csv <> '' do
  begin
    comma := Pos(',', Csv);
    if comma > 0 then
    begin
      pack := Copy(Csv, 1, comma - 1);
      Csv := Copy(Csv, comma + 1, Length(Csv) - comma);
    end
    else
    begin
      pack := Csv;
      Csv := '';
    end;
    pack := Trim(pack);
    if pack = '' then
      Continue;
    WizardForm.StatusLabel.Caption := 'Downloading component: ' + pack + ' (this may take a few minutes)...';
    WizardForm.Refresh;
    if not Exec(ExePath, '--install ' + pack, ExpandConstant('{app}'),
                SW_HIDE, ewWaitUntilTerminated, rc) or (rc <> 0) then
      Result := Result + 1;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  failed, rc: Integer;
  packsToInstall: String;
  updateError: String;
begin
  // Before the new core overwrites manifest.json, snapshot the existing one so the updater's
  // --install can tell whether an already-present component (TensorRT/RIFE) is unchanged across
  // this upgrade and skip re-downloading it. ssInstall fires while the old install is still intact;
  // a fresh install has no manifest.json yet, so nothing is snapshotted.
  if CurStep = ssInstall then
  begin
    // a silent run shows no Components page: the declined mark applies here
    ApplyTrtDecline;
    if FileExists(ExpandConstant('{app}\manifest.json')) then
      FileCopy(ExpandConstant('{app}\manifest.json'),
               ExpandConstant('{app}\manifest.prev.json'), False);
    Exit;
  end;

  if CurStep <> ssPostInstall then
    Exit;

  // Mark this copy as installed by setup before the updater first runs in it: the updater keeps the
  // plain shared-store ref id (mpv-animejanai, which [UninstallRun] drops) for a copy with this
  // marker or an unins???.exe whose folder this setup's uninstall entry (HKCU ...\Uninstall\
  // <AppId>_is1, InstallLocation) names or that has no entry yet, and a per-copy id for any other
  // copy (a portable zip, or a copy of this folder elsewhere). The marker covers any point where the
  // uninstaller isn't written yet. [UninstallDelete] removes it with the folder.
  SaveStringToFile(ExpandConstant('{app}\installed-by-setup.txt'),
    'Installed by the mpv-AnimeJaNai setup. AnimeJaNaiUpdater reads this file; keep it.' + #13#10, False);

  if TransactionalInstall then
  begin
    WizardForm.StatusLabel.Caption := 'Updating AnimeJaNai and preserving addon settings...';
    updateError := RunUpdater(ExpandConstant('{tmp}\ajn-staged\{#UpdaterExe}'),
      '--apply-staged "' + ExpandConstant('{app}') + '" "' + ExpandConstant('{tmp}\ajn-staged') + '"', ExpandConstant('{tmp}'));
    if updateError <> '' then RaiseException(updateError);
  end;

  // Refresh the shell so the new file associations take effect.
  SHChangeNotify($08000000, $0000, 0, 0);

  // Re-detect from the now-installed updater: network may be available now even
  // if it wasn't at wizard start, giving authoritative GPU-matched pack names.
#ifndef InstallerTest
  RunRecommend(ExpandConstant('{app}\{#UpdaterExe}'));
#endif

  failed := 0;
  if CompPage.Values[0] and (TrtPacks <> '') then
    failed := failed + InstallPacks(TrtPacks)
  else if HasNvidia and not NativeGpu and not CompPage.Values[0] then
    // TensorRT unticked where it's on by default (RTX 20 / GTX 16 series): remember it, so the
    // Manager's first-run setup and updates don't install it. On RTX 30 and newer it's off by
    // default already.
    Exec(ExpandConstant('{app}\{#UpdaterExe}'), '--decline tensorrt', ExpandConstant('{app}'),
         SW_HIDE, ewWaitUntilTerminated, rc);
  if CompPage.Values[1] and (RifePack <> '') then
  begin
    packsToInstall := RifePack;
    failed := failed + InstallPacks(packsToInstall);
  end;

  WizardForm.StatusLabel.Caption := '';

  // The pre-upgrade manifest snapshot has served its purpose (the updater consulted it above).
  DeleteFile(ExpandConstant('{app}\manifest.prev.json'));

  // Suppressible: /SUPPRESSMSGBOXES (silent and unattended installs) answers
  // it with OK instead of blocking until someone clicks it.
  if failed > 0 then
    SuppressibleMsgBox('Some components could not be downloaded (you may be offline). ' +
           'AnimeJaNai will still play video; open the AnimeJaNai Manager ' +
           '(Ctrl+E in the player) later to finish installing them.',
           mbInformation, MB_OK, IDOK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  i: Integer;
  names: TArrayOfString;
  current, prefix, updateError: String;
begin
  if CurUninstallStep <> usUninstall then Exit;
  if FileExists(ExpandConstant('{app}\addon-package.json')) and
    FileExists(ExpandConstant('{app}\{#UpdaterExe}')) then
  begin
    updateError := RunUpdater(ExpandConstant('{app}\{#UpdaterExe}'), '--prepare-uninstall', ExpandConstant('{app}'));
    if updateError <> '' then RaiseException(updateError);
  end;
  // A data directory may have been shared or moved. Compare the complete
  // quoted executable and login verb, rather than deleting a name by itself.
  prefix := '"' + ExpandConstant('{app}\addon-host\ajn-addon-launcher.exe') + '" "login"';
  if RegGetValueNames(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', names) then
    for i := 0 to GetArrayLength(names) - 1 do
      if Pos('AnimeJaNai.Addons.', names[i]) = 1 then
        if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', names[i], current) then
          if (CompareText(current, prefix) = 0) or (CompareText(Copy(current, 1, Length(prefix) + 1), prefix + ' ') = 0) then
            RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', names[i]);
end;
