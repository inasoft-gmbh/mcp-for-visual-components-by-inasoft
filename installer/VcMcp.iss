; MCP by Inasoft - MCP server for Visual Components
; Copyright (C) 2026 Inasoft Systems GmbH
; SPDX-License-Identifier: AGPL-3.0-only
; Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

; Installer for the Visual Components MCP server plugin (Inno Setup 6.4 or newer).
; Build with build-installer.ps1, which builds the plugin first and passes AppVersion / signing options.
;
; What it does:
;   - finds all Visual Components installations (registry and program folder) and lets the user pick the targets
;   - installs .NET Framework 4.8 (download from Microsoft) if it is missing
;   - copies UX.VcMcp.dll, VcMcpBridge.exe and the ribbon icons into every chosen installation
;   - the uninstaller removes them again from all those installations (the user settings in %APPDATA%\VcMcp stay)
; Silent installation:  MCP_for_Visual_Components_by_Inasoft_Setup_<version>.exe /VERYSILENT /VCDIR="C:\Program Files\Visual Components\Visual Components Professional 5.1"
;   (several folders separated by ';'; without /VCDIR all detected installations of version 5 or newer are used)

#ifndef AppVersion
  ; three-part version (major.minor.patch) from the file VERSION, as in SQL4automation
  #define VersionFile FileOpen(AddBackslash(SourcePath) + "..\VERSION")
  #define AppVersion Trim(FileRead(VersionFile))
  #expr FileClose(VersionFile)
#endif
#ifndef OutputDir
  #define OutputDir AddBackslash(SourcePath) + "output"
#endif
#ifndef OutputSuffix
  #define OutputSuffix ""
#endif
#define BinDir AddBackslash(SourcePath) + "..\bin\Release"
#define IconDir AddBackslash(SourcePath) + "..\src\VcMcp.Plugin\Icons\Mcp"

[Setup]
AppId={{09F5E86D-A065-41BF-B75A-738B8BA1A56E}
AppName=MCP for Visual Components by Inasoft
AppVersion={#AppVersion}
AppVerName=MCP for Visual Components by Inasoft {#AppVersion}
AppPublisher=Inasoft Systems GmbH
AppPublisherURL=https://www.inasoft.ch
AppSupportURL=https://www.inasoft.ch
VersionInfoVersion={#AppVersion}
VersionInfoDescription=MCP for Visual Components by Inasoft - Setup
VersionInfoCopyright=Copyright (C) 2026 Inasoft Systems GmbH, AGPL-3.0-only
LicenseFile=..\LICENSE
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DefaultDirName={autopf}\Inasoft\Visual Components MCP Server
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=admin
WizardStyle=modern
WizardSmallImageFile=assets\WizardSmall100.bmp,assets\WizardSmall125.bmp,assets\WizardSmall150.bmp,assets\WizardSmall175.bmp,assets\WizardSmall200.bmp
WizardImageFile=assets\WizardLarge100.bmp,assets\WizardLarge125.bmp,assets\WizardLarge150.bmp,assets\WizardLarge175.bmp,assets\WizardLarge200.bmp
SetupIconFile=assets\VcMcp.ico
UninstallDisplayIcon={app}\VcMcp.ico
UninstallDisplayName=MCP for Visual Components by Inasoft
OutputDir={#OutputDir}
OutputBaseFilename=MCP_for_Visual_Components_by_Inasoft_Setup_{#AppVersion}{#OutputSuffix}
Compression=lzma2/max
SolidCompression=yes
ShowLanguageDialog=yes
#ifdef SignToolName
SignTool={#SignToolName}
SignedUninstaller=yes
#endif

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"; InfoBeforeFile: "assets\Notice-en.txt"
Name: "de"; MessagesFile: "compiler:Languages\German.isl"; InfoBeforeFile: "assets\Notice-de.txt"

[CustomMessages]
en.TargetsCaption=Visual Components installations
en.TargetsDescription=Choose the installations that get the MCP server plugin.
en.TargetsInfo=The plugin supports Visual Components 5 and newer. Version 4 is not supported.
en.AddFolder=&Add another folder...
en.BrowsePrompt=Select the program folder of a Visual Components installation (it contains VisualComponents.Engine.exe):
en.NotVcFolder=This folder does not contain VisualComponents.Engine.exe:%n%n%1
en.NothingFound=No Visual Components installation was found. Use "Add another folder" to choose its program folder.
en.NoneChecked=Select at least one Visual Components installation.
en.NotSupported=This installation has version %1. The plugin requires Visual Components 5 or newer:%n%n%2
en.VcRunning=Visual Components is running. Close it so that the plugin files can be replaced, then click OK.%n%nCancel stops the setup.
en.VcRunningUninstall=Visual Components is running. Close it so that the plugin files can be removed, then click OK.
en.DotNetMissing=.NET Framework 4.8 is not installed. Setup downloads it from Microsoft and installs it.
en.DotNetFailed=.NET Framework 4.8 could not be installed (exit code %1). Install it from https://dotnet.microsoft.com/download/dotnet-framework/net48 and run this setup again.
en.DotNetDownloadFailed=.NET Framework 4.8 could not be downloaded: %1%n%nInstall it from https://dotnet.microsoft.com/download/dotnet-framework/net48 and run this setup again.
en.FinishInfo=The plugin was installed into:%n%1%nStart Visual Components: the ribbon shows the tab MCP by Inasoft. MCP by Inasoft > Windows > Connect shows how to connect Claude.
de.TargetsCaption=Visual-Components-Installationen
de.TargetsDescription=Wählen Sie die Installationen, die das MCP-Server-Plugin erhalten.
de.TargetsInfo=Das Plugin unterstützt Visual Components ab Version 5. Version 4 wird nicht unterstützt.
de.AddFolder=&Weiteren Ordner hinzufügen...
de.BrowsePrompt=Wählen Sie den Programmordner einer Visual-Components-Installation (er enthält VisualComponents.Engine.exe):
de.NotVcFolder=Dieser Ordner enthält keine VisualComponents.Engine.exe:%n%n%1
de.NothingFound=Es wurde keine Visual-Components-Installation gefunden. Wählen Sie den Programmordner mit "Weiteren Ordner hinzufügen".
de.NoneChecked=Wählen Sie mindestens eine Visual-Components-Installation.
de.NotSupported=Diese Installation hat die Version %1. Das Plugin braucht Visual Components ab Version 5:%n%n%2
de.VcRunning=Visual Components läuft. Schliessen Sie es, damit die Plugin-Dateien ersetzt werden können, und klicken Sie dann auf OK.%n%nAbbrechen beendet das Setup.
de.VcRunningUninstall=Visual Components läuft. Schliessen Sie es, damit die Plugin-Dateien entfernt werden können, und klicken Sie dann auf OK.
de.DotNetMissing=.NET Framework 4.8 ist nicht installiert. Das Setup lädt es von Microsoft herunter und installiert es.
de.DotNetFailed=.NET Framework 4.8 konnte nicht installiert werden (Exit-Code %1). Installieren Sie es von https://dotnet.microsoft.com/download/dotnet-framework/net48 und starten Sie dieses Setup erneut.
de.DotNetDownloadFailed=.NET Framework 4.8 konnte nicht heruntergeladen werden: %1%n%nInstallieren Sie es von https://dotnet.microsoft.com/download/dotnet-framework/net48 und starten Sie dieses Setup erneut.
de.FinishInfo=Das Plugin wurde installiert in:%n%1%nStarten Sie Visual Components: Im Ribbon erscheint der Reiter MCP by Inasoft. MCP by Inasoft > Fenster > Verbinden zeigt, wie Claude verbunden wird.

[Files]
; documentation and icon in the setup's own folder
Source: "..\README.md";      DestDir: "{app}"; Flags: ignoreversion
Source: "..\INSTALL.md";     DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE";        DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE-ADDITIONAL-TERMS.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\COMMERCIAL-LICENSE.md";       DestDir: "{app}"; Flags: ignoreversion
Source: "assets\VcMcp.ico";  DestDir: "{app}"; Flags: ignoreversion
; plugin payload: copied by the [Code] section into every selected Visual Components installation
; header and finish page logos, one bitmap per display scaling ([Code] LayoutHeaderLogo, LayoutFinishLogo)
Source: "assets\HeaderLogo*.bmp";    Flags: dontcopy
Source: "assets\FinishLogo*.bmp";    Flags: dontcopy
Source: "{#BinDir}\UX.VcMcp.dll";    DestDir: "{tmp}\payload"; Flags: dontcopy
Source: "{#BinDir}\UX.VcMcp.pdb";    DestDir: "{tmp}\payload"; Flags: dontcopy
Source: "{#BinDir}\VcMcpBridge.exe"; DestDir: "{tmp}\payload"; Flags: dontcopy
Source: "{#IconDir}\*.svg";          DestDir: "{tmp}\payload\icons"; Flags: dontcopy

[Code]
const
  TargetsKey = 'Software\Inasoft\VcMcp';
  DotNet48Release = 528040;
  DotNetUrl = 'https://go.microsoft.com/fwlink/?linkid=2088631';  { Microsoft: .NET Framework 4.8 offline installer }
  IconNames = 'mcpClaudeCode.svg;mcpClaudeDesktop.svg;mcpClient.svg;mcpClosed.svg;mcpInfo.svg;mcpLog.svg;mcpNoClient.svg;mcpOpen.svg;mcpSettings.svg;mcpStart.svg;mcpStop.svg';

var
  TargetsPage: TWizardPage;
  TargetList: TNewCheckListBox;
  TargetPaths: TStringList;      { program folder per list item, same index }
  TargetVersions: TStringList;   { version per list item }
  DownloadPage: TDownloadWizardPage;
  InstalledTargets: TStringList;
  RestartAfterDotNet: Boolean;

{ ---------------------------------------------------------------- helpers }

function NormDir(const Dir: String): String;
begin
  Result := RemoveBackslashUnlessRoot(Trim(Dir));
end;

function IsVcFolder(const Dir: String): Boolean;
begin
  Result := (Dir <> '') and FileExists(AddBackslash(Dir) + 'VisualComponents.Engine.exe');
end;

function VcVersionOf(const Dir: String): String;
begin
  if not GetVersionNumbersString(AddBackslash(Dir) + 'VisualComponents.Engine.exe', Result) then
    Result := '?';
end;

function IsSupportedVersion(const Version: String): Boolean;
begin
  { Visual Components 5 and newer; version 4 is not supported }
  Result := StrToIntDef(Copy(Version, 1, Pos('.', Version + '.') - 1), 0) >= 5;
end;

procedure SplitList(const S: String; List: TStringList);
var
  Rest, Part: String;
  P: Integer;
begin
  Rest := S;
  while Rest <> '' do
  begin
    P := Pos(';', Rest);
    if P = 0 then begin Part := Rest; Rest := ''; end
    else begin Part := Copy(Rest, 1, P - 1); Rest := Copy(Rest, P + 1, Length(Rest)); end;
    Part := NormDir(Part);
    if Part <> '' then List.Add(Part);
  end;
end;

function JoinList(List: TStringList): String;
var
  I: Integer;
begin
  Result := '';
  for I := 0 to List.Count - 1 do
  begin
    if Result <> '' then Result := Result + ';';
    Result := Result + List[I];
  end;
end;

function JoinLines(List: TStringList): String;
var
  I: Integer;
begin
  Result := '';
  for I := 0 to List.Count - 1 do
    Result := Result + '  ' + List[I] + #13#10;
end;

function ListHasDir(List: TStringList; const Dir: String): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 0 to List.Count - 1 do
    if CompareText(List[I], NormDir(Dir)) = 0 then begin Result := True; Exit; end;
end;

function PreviousTargets(): String;
begin
  if not RegQueryStringValue(HKLM64, TargetsKey, 'Targets', Result) then Result := '';
end;

{ ---------------------------------------------------------------- Visual Components detection }

procedure AddFound(const Name, Dir: String; Found, FoundNames: TStringList);
var
  D: String;
begin
  D := NormDir(Dir);
  if IsVcFolder(D) and not ListHasDir(Found, D) then
  begin
    Found.Add(D);
    if Name <> '' then FoundNames.Add(Name) else FoundNames.Add(ExtractFileName(D));
  end;
end;

procedure ScanUninstallKey(RootKey: Integer; Found, FoundNames: TStringList);
var
  Keys: TArrayOfString;
  I: Integer;
  Base, Name, Dir: String;
begin
  Base := 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall';
  if RegGetSubkeyNames(RootKey, Base, Keys) then
    for I := 0 to GetArrayLength(Keys) - 1 do
      if RegQueryStringValue(RootKey, Base + '\' + Keys[I], 'DisplayName', Name) and
         (Pos('Visual Components', Name) = 1) and
         RegQueryStringValue(RootKey, Base + '\' + Keys[I], 'InstallLocation', Dir) then
        AddFound(Name, Dir, Found, FoundNames);
end;

procedure DetectVcInstallations(Found, FoundNames: TStringList);
var
  Keys: TArrayOfString;
  I: Integer;
  Dir: String;
  FindRec: TFindRec;
  Root: String;
begin
  { 1. Visual Components' own registry key: HKLM\SOFTWARE\Visual Components\<product>, value Path }
  if RegGetSubkeyNames(HKLM64, 'SOFTWARE\Visual Components', Keys) then
    for I := 0 to GetArrayLength(Keys) - 1 do
      if RegQueryStringValue(HKLM64, 'SOFTWARE\Visual Components\' + Keys[I], 'Path', Dir) then
        AddFound(Keys[I], Dir, Found, FoundNames);
  { 2. uninstall entries }
  ScanUninstallKey(HKLM64, Found, FoundNames);
  ScanUninstallKey(HKLM32, Found, FoundNames);
  { 3. program folder }
  Root := ExpandConstant('{commonpf64}\Visual Components\');
  if FindFirst(Root + '*', FindRec) then
  try
    repeat
      if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY <> 0) and (FindRec.Name <> '.') and (FindRec.Name <> '..') then
        AddFound(FindRec.Name, Root + FindRec.Name, Found, FoundNames);
    until not FindNext(FindRec);
  finally
    FindClose(FindRec);
  end;
end;

{ ---------------------------------------------------------------- target page }

procedure AddTargetItem(const Name, Dir: String; Checked: Boolean);
var
  Version, Caption: String;
begin
  Version := VcVersionOf(Dir);
  Caption := Name + '  (' + Version + ')';
  TargetList.AddCheckBox(Caption, Dir, 0, Checked, True, False, False, nil);
  TargetPaths.Add(Dir);
  TargetVersions.Add(Version);
end;

procedure AddFolderClick(Sender: TObject);
var
  Dir: String;
begin
  Dir := ExpandConstant('{commonpf64}\Visual Components');
  if not BrowseForFolder(CustomMessage('BrowsePrompt'), Dir, False) then Exit;
  Dir := NormDir(Dir);
  if not IsVcFolder(Dir) then
  begin
    MsgBox(FmtMessage(CustomMessage('NotVcFolder'), [Dir]), mbError, MB_OK);
    Exit;
  end;
  if not IsSupportedVersion(VcVersionOf(Dir)) then
  begin
    MsgBox(FmtMessage(CustomMessage('NotSupported'), [VcVersionOf(Dir), Dir]), mbError, MB_OK);
    Exit;
  end;
  if ListHasDir(TargetPaths, Dir) then
  begin
    TargetList.Checked[TargetPaths.IndexOf(Dir)] := True;
    Exit;
  end;
  AddTargetItem(ExtractFileName(Dir), Dir, True);
end;

procedure CreateTargetsPage();
var
  Info: TNewStaticText;
  AddButton: TNewButton;
  Found, FoundNames, Previous: TStringList;
  I: Integer;
  Checked: Boolean;
begin
  TargetsPage := CreateCustomPage(wpWelcome, CustomMessage('TargetsCaption'), CustomMessage('TargetsDescription'));

  Info := TNewStaticText.Create(TargetsPage);
  Info.Parent := TargetsPage.Surface;
  Info.Caption := CustomMessage('TargetsInfo');
  Info.AutoSize := False;
  Info.WordWrap := True;
  Info.Width := TargetsPage.SurfaceWidth;
  Info.Height := ScaleY(30);

  TargetList := TNewCheckListBox.Create(TargetsPage);
  TargetList.Parent := TargetsPage.Surface;
  TargetList.Top := Info.Top + Info.Height + ScaleY(6);
  TargetList.Width := TargetsPage.SurfaceWidth;
  TargetList.Height := TargetsPage.SurfaceHeight - TargetList.Top - ScaleY(34);

  AddButton := TNewButton.Create(TargetsPage);
  AddButton.Parent := TargetsPage.Surface;
  AddButton.Caption := CustomMessage('AddFolder');
  AddButton.Width := ScaleX(200);
  AddButton.Height := ScaleY(24);
  AddButton.Top := TargetList.Top + TargetList.Height + ScaleY(8);
  AddButton.OnClick := @AddFolderClick;

  TargetPaths := TStringList.Create;
  TargetVersions := TStringList.Create;
  Found := TStringList.Create;
  FoundNames := TStringList.Create;
  Previous := TStringList.Create;
  try
    DetectVcInstallations(Found, FoundNames);
    SplitList(PreviousTargets(), Previous);
    { previously chosen folders that the detection did not find (e.g. added by hand) }
    for I := 0 to Previous.Count - 1 do
      if IsVcFolder(Previous[I]) and not ListHasDir(Found, Previous[I]) then
      begin
        Found.Add(Previous[I]);
        FoundNames.Add(ExtractFileName(Previous[I]));
      end;
    { only supported installations (version 5 and newer) are listed }
    for I := 0 to Found.Count - 1 do
      if IsSupportedVersion(VcVersionOf(Found[I])) then
      begin
        if Previous.Count > 0 then Checked := ListHasDir(Previous, Found[I])
        else Checked := True;
        AddTargetItem(FoundNames[I], Found[I], Checked);
      end;
  finally
    Found.Free;
    FoundNames.Free;
    Previous.Free;
  end;
end;

{ targets chosen on the page, or given with /VCDIR for silent installations }
procedure CollectTargets(List: TStringList);
var
  I: Integer;
  Param: String;
begin
  List.Clear;
  Param := ExpandConstant('{param:VCDIR|}');
  if Param <> '' then
  begin
    SplitList(Param, List);
    Exit;
  end;
  for I := 0 to TargetList.Items.Count - 1 do
    if TargetList.Checked[I] then List.Add(TargetPaths[I]);
end;

{ ---------------------------------------------------------------- .NET Framework 4.8 }

function IsDotNet48Installed(): Boolean;
var
  Release: Cardinal;
begin
  Result := RegQueryDWordValue(HKLM64, 'SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full', 'Release', Release) and
            (Release >= DotNet48Release);
end;

function OnDownloadProgress(const Url, FileName: String; const Progress, ProgressMax: Int64): Boolean;
begin
  Result := True;
end;

{ ---------------------------------------------------------------- running Visual Components }

function IsVcRunning(): Boolean;
var
  Locator, Service, Procs: Variant;
begin
  Result := False;
  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Service := Locator.ConnectServer('.', 'root\CIMV2');
    Procs := Service.ExecQuery('SELECT ProcessId FROM Win32_Process WHERE Name = ''VisualComponents.Engine.exe''');
    Result := Procs.Count > 0;
  except
    Log('Could not check for running Visual Components: ' + GetExceptionMessage);
  end;
end;

function WaitForVcClosed(const Msg: String; Silent: Boolean): Boolean;
begin
  Result := True;
  while IsVcRunning() do
  begin
    if Silent then
    begin
      Log('Visual Components is running; silent setup cannot continue.');
      Result := False;
      Exit;
    end;
    if MsgBox(Msg, mbInformation, MB_OKCANCEL) = IDCANCEL then
    begin
      Result := False;
      Exit;
    end;
  end;
end;

{ ---------------------------------------------------------------- wizard events }

{ header image: Inno's header (58 px at 100 %) leaves the square Inasoft logo too small. The header and the window grow
  by HeaderGrow, the pages keep their size, and the logo (assets\HeaderLogo*.bmp, 84 x 84 at 100 % up to 168 x 168 at
  200 %, one bitmap per display scaling, never stretched) fills the header right of the page title. }
const
  HeaderGrow = 32;
var
  HeaderLogo: TBitmapImage;

{ a logo bitmap (assets\<Name><pct>.bmp) of the nearest display scaling as an image on Parent, never stretched }
function CreateLogoImage(Parent: TWinControl; Name: String): TBitmapImage;
var
  Pct, Best: Integer;
  F: String;
begin
  Pct := ScaleY(100);
  Best := 100;
  if Pct >= 113 then Best := 125;
  if Pct >= 138 then Best := 150;
  if Pct >= 163 then Best := 175;
  if Pct >= 188 then Best := 200;
  F := Name + IntToStr(Best) + '.bmp';
  ExtractTemporaryFile(F);
  Result := TBitmapImage.Create(WizardForm);
  Result.Parent := Parent;
  Result.Bitmap.LoadFromFile(ExpandConstant('{tmp}\') + F);
  Result.Stretch := False;
  Result.Center := False;
  Result.Width := Result.Bitmap.Width;
  Result.Height := Result.Bitmap.Height;
end;

procedure LayoutHeaderLogo();
var
  D, S, W: Integer;
begin
  D := ScaleY(HeaderGrow);
  WizardForm.ClientHeight := WizardForm.ClientHeight + D;
  WizardForm.MainPanel.Height := WizardForm.MainPanel.Height + D;
  WizardForm.Bevel1.Top := WizardForm.Bevel1.Top + D;
  WizardForm.InnerNotebook.Top := WizardForm.InnerNotebook.Top + D;
  WizardForm.WizardSmallBitmapImage.Visible := False;
  HeaderLogo := CreateLogoImage(WizardForm.MainPanel, 'HeaderLogo');
  S := HeaderLogo.Height;
  HeaderLogo.Top := (WizardForm.MainPanel.ClientHeight - S) div 2;
  HeaderLogo.Left := WizardForm.MainPanel.ClientWidth - S - ScaleX(10);
  W := HeaderLogo.Left - WizardForm.PageNameLabel.Left - ScaleX(8);
  WizardForm.PageNameLabel.Width := W;
  WizardForm.PageDescriptionLabel.Width := W;
end;

{ finish page: the white background is assets\WizardLarge*.bmp, the logo a separate image whose top (the stripes) sits
  on the first line of the page title; the background is not stretched although the window grew }
procedure LayoutFinishLogo();
var
  Img: TBitmapImage;
begin
  WizardForm.WizardBitmapImage2.Stretch := False;
  Img := CreateLogoImage(WizardForm.FinishedPage, 'FinishLogo');
  Img.Left := WizardForm.WizardBitmapImage2.Left + (WizardForm.WizardBitmapImage2.Width - Img.Width) div 2;
  { the cap height of the bold title starts a few pixels below the label's top }
  Img.Top := WizardForm.FinishedHeadingLabel.Top + ScaleY(4);
end;

procedure InitializeWizard();
begin
  LayoutHeaderLogo();
  LayoutFinishLogo();
  InstalledTargets := TStringList.Create;
  CreateTargetsPage();
  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing), SetupMessage(msgPreparingDesc), @OnDownloadProgress);
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = TargetsPage.ID) and (TargetList.Items.Count = 0) then
    MsgBox(CustomMessage('NothingFound'), mbInformation, MB_OK);
  if CurPageID = wpFinished then
  begin
    WizardForm.FinishedLabel.Caption := FmtMessage(CustomMessage('FinishInfo'), [JoinLines(InstalledTargets)]);
    { the label keeps the height of the standard text otherwise: the last lines were cut off }
    WizardForm.FinishedLabel.AdjustHeight();
  end;
end;

function CheckedCount(): Integer;
var
  I: Integer;
begin
  Result := 0;
  for I := 0 to TargetList.Items.Count - 1 do
    if TargetList.Checked[I] then Result := Result + 1;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if CurPageID = TargetsPage.ID then
  begin
    if CheckedCount() = 0 then
    begin
      MsgBox(CustomMessage('NoneChecked'), mbError, MB_OK);
      Result := False;
    end;
  end
  else if (CurPageID = wpReady) and not IsDotNet48Installed() then
  begin
    MsgBox(CustomMessage('DotNetMissing'), mbInformation, MB_OK);
    DownloadPage.Clear;
    DownloadPage.Add(DotNetUrl, 'ndp48-x86-x64-allos-enu.exe', '');
    DownloadPage.Show;
    try
      try
        DownloadPage.Download;
      except
        if not DownloadPage.AbortedByUser then
          MsgBox(FmtMessage(CustomMessage('DotNetDownloadFailed'), [GetExceptionMessage]), mbCriticalError, MB_OK);
        Result := False;
      end;
    finally
      DownloadPage.Hide;
    end;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
  Installer: String;
begin
  Result := '';
  if not IsDotNet48Installed() then
  begin
    Installer := ExpandConstant('{tmp}\ndp48-x86-x64-allos-enu.exe');
    if not FileExists(Installer) then
    begin
      { silent installations skip the wizard pages, so download here }
      try
        DownloadTemporaryFile(DotNetUrl, 'ndp48-x86-x64-allos-enu.exe', '', @OnDownloadProgress);
      except
        Result := FmtMessage(CustomMessage('DotNetDownloadFailed'), [GetExceptionMessage]);
        Exit;
      end;
    end;
    Log('Installing .NET Framework 4.8');
    if not Exec(Installer, '/q /norestart', '', SW_SHOW, ewWaitUntilTerminated, ResultCode) then
      ResultCode := -1;
    if (ResultCode = 3010) or (ResultCode = 1641) then
      RestartAfterDotNet := True
    else if ResultCode <> 0 then
    begin
      Result := FmtMessage(CustomMessage('DotNetFailed'), [IntToStr(ResultCode)]);
      Exit;
    end;
  end;
  if not WaitForVcClosed(CustomMessage('VcRunning'), WizardSilent()) then
    Result := CustomMessage('VcRunning');
end;

function NeedRestart(): Boolean;
begin
  Result := RestartAfterDotNet;
end;

procedure CopyPluginInto(const Dir: String);
var
  Src: String;
  Icons: TStringList;
  I: Integer;
begin
  Src := ExpandConstant('{tmp}\payload\');
  Log('Installing the plugin into ' + Dir);
  if not CopyFile(Src + 'UX.VcMcp.dll', AddBackslash(Dir) + 'UX.VcMcp.dll', False) then
    RaiseException('Could not copy UX.VcMcp.dll to ' + Dir);
  CopyFile(Src + 'UX.VcMcp.pdb', AddBackslash(Dir) + 'UX.VcMcp.pdb', False);
  CopyFile(Src + 'VcMcpBridge.exe', AddBackslash(Dir) + 'VcMcpBridge.exe', False);
  ForceDirectories(AddBackslash(Dir) + 'Icons\Mcp');
  Icons := TStringList.Create;
  try
    SplitList(IconNames, Icons);
    for I := 0 to Icons.Count - 1 do
      CopyFile(Src + 'icons\' + Icons[I], AddBackslash(Dir) + 'Icons\Mcp\' + Icons[I], False);
  finally
    Icons.Free;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Targets, All: TStringList;
  I: Integer;
begin
  if CurStep = ssInstall then
  begin
    Targets := TStringList.Create;
    try
      CollectTargets(Targets);
      if Targets.Count = 0 then
        { silent installation without /VCDIR: all detected installations of version 5 or newer }
        for I := 0 to TargetPaths.Count - 1 do
          if IsSupportedVersion(TargetVersions[I]) then Targets.Add(TargetPaths[I]);
      if Targets.Count = 0 then
        RaiseException('No Visual Components installation selected.');
      ExtractTemporaryFiles('{tmp}\payload\*');
      ExtractTemporaryFiles('{tmp}\payload\icons\*');
      for I := 0 to Targets.Count - 1 do
      begin
        if not IsVcFolder(Targets[I]) then
          RaiseException('Not a Visual Components program folder: ' + Targets[I]);
        if not IsSupportedVersion(VcVersionOf(Targets[I])) then
          RaiseException('Visual Components ' + VcVersionOf(Targets[I]) + ' is not supported (version 5 or newer is required): ' + Targets[I]);
        CopyPluginInto(Targets[I]);
        InstalledTargets.Add(Targets[I]);
      end;
    finally
      Targets.Free;
    end;
  end
  else if CurStep = ssPostInstall then
  begin
    { remember all folders that have the plugin (earlier ones too), for updates and the uninstaller }
    All := TStringList.Create;
    try
      SplitList(PreviousTargets(), All);
      for I := 0 to InstalledTargets.Count - 1 do
        if not ListHasDir(All, InstalledTargets[I]) then All.Add(InstalledTargets[I]);
      RegWriteStringValue(HKLM64, TargetsKey, 'Targets', JoinList(All));
    finally
      All.Free;
    end;
  end;
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo, MemoComponentsInfo,
  MemoGroupInfo, MemoTasksInfo: String): String;
var
  Targets: TStringList;
  I: Integer;
begin
  Targets := TStringList.Create;
  try
    CollectTargets(Targets);
    Result := CustomMessage('TargetsCaption') + ':' + NewLine;
    for I := 0 to Targets.Count - 1 do
      Result := Result + Space + Targets[I] + NewLine;
    if not IsDotNet48Installed() then
      Result := Result + NewLine + '.NET Framework 4.8' + NewLine + Space + CustomMessage('DotNetMissing') + NewLine;
  finally
    Targets.Free;
  end;
end;


{ ---------------------------------------------------------------- uninstall }

function InitializeUninstall(): Boolean;
begin
  Result := WaitForVcClosed(CustomMessage('VcRunningUninstall'), UninstallSilent());
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Targets, Icons: TStringList;
  I, K: Integer;
  Dir: String;
begin
  if CurUninstallStep <> usUninstall then Exit;
  Targets := TStringList.Create;
  Icons := TStringList.Create;
  try
    SplitList(PreviousTargets(), Targets);
    SplitList(IconNames, Icons);
    for I := 0 to Targets.Count - 1 do
    begin
      Dir := AddBackslash(Targets[I]);
      Log('Removing the plugin from ' + Dir);
      DeleteFile(Dir + 'UX.VcMcp.dll');
      DeleteFile(Dir + 'UX.VcMcp.pdb');
      DeleteFile(Dir + 'VcMcpBridge.exe');
      for K := 0 to Icons.Count - 1 do
        DeleteFile(Dir + 'Icons\Mcp\' + Icons[K]);
      RemoveDir(Dir + 'Icons\Mcp');
    end;
    RegDeleteKeyIncludingSubkeys(HKLM64, TargetsKey);
  finally
    Targets.Free;
    Icons.Free;
  end;
end;
