; Who can change the install folder. Included by OpenNetLimit.iss, and by InstallerFolderTests, which
; builds a small setup around it that checks and makes folders and installs nothing.
[Code]
const
  { Administrators own it, and only they and SYSTEM can change it. Everyone else can read and run
    what's in it. Nothing comes down from the folder above. }
#ifdef TestAccount
  LockedRights = 'O:{#TestAccount}D:P(A;OICI;FA;;;{#TestAccount})(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)';
#else
  LockedRights = 'O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)';
#endif
  TrustedInstaller = 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464';
  { Writing, appending, both kinds of attributes, deleting, changing the rights, taking ownership,
    and the generic rights that include any of those. }
  AnyWrite = $500D0156;
  { Deleting, renaming or replacing a folder in another one, or that one itself: deleting what's in
    it, deleting, changing the rights, taking ownership, and the generic right with all of those. }
  AnyReplacing = $100D0040;
  { The rights written as letters that include none of the above. }
  NotWriting = 'FR GR FX GX CC SW WP LO RC';
  NotReplacing = 'FR GR FX GX FW GW CC DC LC SW RP WP LO CR RC';

type
  TSecurityAttributes = record
    Size: DWORD;
    Descriptor: NativeUInt;
    Inherit: BOOL;
  end;

function OpenItem(Name: String; Access, Share: DWORD; Security: NativeUInt; Disposition, Flags: DWORD; Template: HANDLE): HANDLE;
external 'CreateFileW@kernel32.dll stdcall setuponly';
function CloseItem(Item: HANDLE): BOOL;
external 'CloseHandle@kernel32.dll stdcall setuponly';
function GetSecurityInfo(Item: HANDLE; ItemType, Information: DWORD; var Owner, Group, Dacl, Sacl, Descriptor: NativeUInt): DWORD;
external 'GetSecurityInfo@advapi32.dll stdcall setuponly';
function DescriptorToText(Descriptor: NativeUInt; Revision, Information: DWORD; var Text: NativeUInt; var Size: DWORD): BOOL;
external 'ConvertSecurityDescriptorToStringSecurityDescriptorW@advapi32.dll stdcall setuponly';
function TextToDescriptor(Text: String; Revision: DWORD; var Descriptor: NativeUInt; var Size: DWORD): BOOL;
external 'ConvertStringSecurityDescriptorToSecurityDescriptorW@advapi32.dll stdcall setuponly';
function CreateDirectory(Name: String; var Security: TSecurityAttributes): BOOL;
external 'CreateDirectoryW@kernel32.dll stdcall setuponly';
function CopyText(Target: String; Source: NativeUInt; Size: Integer): NativeUInt;
external 'lstrcpynW@kernel32.dll stdcall setuponly';
function FreeMemory(Memory: NativeUInt): NativeUInt;
external 'LocalFree@kernel32.dll stdcall setuponly';
function TextToSid(Text: String; var Sid: NativeUInt): BOOL;
external 'ConvertStringSidToSidW@advapi32.dll stdcall setuponly';
function LookupAccount(Computer, Sid: NativeUInt; Name: String; var NameSize: DWORD; Domain: String; var DomainSize: DWORD; var Kind: DWORD): BOOL;
external 'LookupAccountSidW@advapi32.dll stdcall setuponly';

{ The owner and access list of a file or folder as SDDL text, or nothing when it can't be read. For
  a link it's the link's own, or with Follow the ones of what it points at. }
function SecurityOf(const Path: String; Follow: Boolean): String;
var
  Item: HANDLE;
  Flags, Size: DWORD;
  Owner, Group, Dacl, Sacl, Descriptor, Text: NativeUInt;
begin
  Result := '';
  Flags := $02000000;
  if not Follow then
    Flags := Flags or $00200000;
  Item := OpenItem(Path, $20000, 7, 0, 3, Flags, 0);
  if Item = -1 then
    Exit;
  if GetSecurityInfo(Item, 1, 5, Owner, Group, Dacl, Sacl, Descriptor) = 0 then
  begin
    if DescriptorToText(Descriptor, 1, 5, Text, Size) then
    begin
      SetLength(Result, Size);
      CopyText(Result, Text, Size);
      Result := Copy(Result, 1, Pos(#0, Result + #0) - 1);
      FreeMemory(Text);
    end;
    FreeMemory(Descriptor);
  end;
  CloseItem(Item);
end;

{ SYSTEM, administrators, or Windows' own installer. }
function IsTrusted(const Account: String): Boolean;
begin
  Result := (Account = 'SY') or (Account = 'BA') or (Account = TrustedInstaller);
#ifdef TestAccount
  Result := Result or (Account = '{#TestAccount}');
#endif
end;

{ Rights come as a number (0x1301bf) or as pairs of letters (SDGXGWGR). Of the pairs, only the
  harmless ones include nothing from the mask. }
function RightsInclude(Rights: String; Mask: DWORD; const Harmless: String): Boolean;
begin
  if Pos('0x', Rights) = 1 then
  begin
    Result := (StrToInt64Def('$' + Copy(Rights, 3, Length(Rights)), Mask) and Mask) <> 0;
    Exit;
  end;
  Result := False;
  while (Rights <> '') and not Result do
  begin
    Result := Pos(Copy(Rights, 1, 2), Harmless) = 0;
    Delete(Rights, 1, 2);
  end;
end;

{ The first account besides administrators and SYSTEM that SDDL text gives a right in the mask, or
  nothing. An owner can always give themselves the rights, so the owner has to be one of them too. CO
  and OW (CREATOR OWNER and OWNER RIGHTS) stand for an owner. For text that can't be read it's ?.
  ItselfOnly leaves out the rights that only what gets put in the folder has. }
function OtherWith(const Security: String; Mask: DWORD; const Harmless: String; ItselfOnly: Boolean): String;
var
  Entries: String;
  Fields: TArrayOfString;
  Start, Stop: Integer;
begin
  { No list at all lets everyone do everything. }
  Result := 'WD';
  if Pos('NO_ACCESS_CONTROL', Security) > 0 then
    Exit;
  Result := '?';
  Start := Pos('D:', Security);
  if (Pos('O:', Security) <> 1) or (Start = 0) then
    Exit;
  Result := Copy(Security, 3, Start - 3);
  if not IsTrusted(Result) then
    Exit;
  Entries := Copy(Security, Start, Length(Security));
  while Pos('(', Entries) > 0 do
  begin
    Delete(Entries, 1, Pos('(', Entries));
    Stop := Pos(')', Entries);
    Fields := StringSplit(Copy(Entries, 1, Stop - 1), [';'], stAll);
    Result := '?';
    if GetArrayLength(Fields) < 6 then
      Exit;
    Result := Fields[5];
    { D, OD and XD take rights away. }
    if (Pos('D', Fields[0]) = 0) and RightsInclude(Fields[2], Mask, Harmless) and not IsTrusted(Result)
      and (Result <> 'CO') and (Result <> 'OW') and not (ItselfOnly and (Pos('IO', Fields[1]) > 0)) then
      Exit;
    Delete(Entries, 1, Stop);
  end;
  Result := '';
end;

{ Whether SDDL text lets anyone but administrators and SYSTEM change the item or what gets put in it. }
function OthersCanChange(const Security: String): Boolean;
begin
  Result := OtherWith(Security, AnyWrite, NotWriting, False) <> '';
end;

{ The account besides administrators and SYSTEM that SDDL text lets rename or replace this folder or
  one in it, or nothing. Everyone can add folders to C:\ and to a data drive, which replaces nothing,
  and nobody can rename or delete a drive's own folder, whatever its rights say. }
function OtherWhoCanReplace(const Security: String; IsDrive: Boolean): String;
begin
  if IsDrive then
    Result := OtherWith(Security, AnyReplacing and not $10000, NotReplacing + ' SD', True)
  else
    Result := OtherWith(Security, AnyReplacing, NotReplacing, True);
end;

{ An account's name as Windows shows it, from the way SDDL text writes it. }
function AccountName(const Account: String): String;
var
  Sid: NativeUInt;
  Name, Domain: String;
  NameSize, DomainSize, Kind: DWORD;
begin
  Result := Account;
  if not TextToSid(Account, Sid) then
    Exit;
  NameSize := 256;
  DomainSize := 256;
  SetLength(Name, NameSize);
  SetLength(Domain, DomainSize);
  if LookupAccount(0, Sid, Name, NameSize, Domain, DomainSize, Kind) then
  begin
    Result := Copy(Name, 1, NameSize);
    if DomainSize > 0 then
      Result := Copy(Domain, 1, DomainSize) + '\' + Result;
  end;
  FreeMemory(Sid);
end;

{ Whether others can change this folder or anything in it. A link has to pass twice: the link, and
  what it points at. }
function FolderIsOpen(const Folder: String): Boolean;
var
  Found: TFindRec;
  Path: String;
begin
  Result := OthersCanChange(SecurityOf(Folder, False)) or OthersCanChange(SecurityOf(Folder, True))
    or not FindFirst(AddBackslash(Folder) + '*', Found);
  if Result then
  begin
    Log('Others can change ' + Folder + ' ' + SecurityOf(Folder, True));
    Exit;
  end;
  try
    repeat
      Path := AddBackslash(Folder) + Found.Name;
      if (Found.Name = '.') or (Found.Name = '..') then
        Continue;
      if (Found.Attributes and (FILE_ATTRIBUTE_DIRECTORY or FILE_ATTRIBUTE_REPARSE_POINT)) = FILE_ATTRIBUTE_DIRECTORY then
        Result := FolderIsOpen(Path)
      else if OthersCanChange(SecurityOf(Path, False)) or OthersCanChange(SecurityOf(Path, True)) then
      begin
        Result := True;
        Log('Others can change ' + Path + ' ' + SecurityOf(Path, True));
      end;
    until Result or not FindNext(Found);
  finally
    FindClose(Found);
  end;
end;

function FolderIsEmpty(const Folder: String): Boolean;
var
  Found: TFindRec;
begin
  Result := FindFirst(AddBackslash(Folder) + '*', Found);
  if Result then
  try
    repeat
      Result := (Found.Name = '.') or (Found.Name = '..');
    until not Result or not FindNext(Found);
  finally
    FindClose(Found);
  end;
end;

{ Makes a folder, and the ones above it that are missing, with these rights from the start. There's
  no moment when someone else could put a file in it. }
function MakeLockedFolder(const Folder: String): Boolean;
var
  Parent: String;
  Security: TSecurityAttributes;
  Size: DWORD;
begin
  Parent := ExtractFileDir(Folder);
  Result := DirExists(Parent) or ((Parent <> Folder) and MakeLockedFolder(Parent));
  if not Result then
    Exit;
  Result := TextToDescriptor(LockedRights, 1, Security.Descriptor, Size);
  if not Result then
    Exit;
  Security.Size := 12;
  Security.Inherit := False;
  Result := CreateDirectory(Folder, Security);
  FreeMemory(Security.Descriptor);
end;

{ Which folder above this one lets others rename or replace what's in it, and who, or nothing. With
  that they could swap the whole install folder while the service is stopped, locked or not. The
  ones that aren't there yet are made locked. }
function ProblemAbove(const Folder: String): String;
var
  Above, Next, Account: String;
begin
  Result := '';
  Above := ExtractFileDir(Folder);
  Next := ExtractFileDir(Above);
  while (Above <> '') and (Result = '') do
  begin
    if DirExists(Above) then
    begin
      Account := OtherWhoCanReplace(SecurityOf(Above, False), Next = Above);
      if Account = '' then
        Account := OtherWhoCanReplace(SecurityOf(Above, True), Next = Above);
      if Account = '?' then
        Result := FmtMessage(CustomMessage('FolderOpenToOthers'), [Above])
      else if Account <> '' then
        Result := FmtMessage(CustomMessage('FolderAboveOpen'), [Above, AccountName(Account)]);
      if Result <> '' then
        Log('Others can replace what is in ' + Above + ' ' + SecurityOf(Above, True));
    end;
    if Next = Above then
      Break;
    Above := Next;
    Next := ExtractFileDir(Above);
  end;
end;

{ Why the service can't run from this folder, or nothing. A new or empty folder is fine, since
  PrepareFolder makes it safe, as long as nobody else can swap it from a folder above. }
function FolderProblem(const Folder: String): String;
begin
  if DirExists(Folder) and not FolderIsEmpty(Folder) and FolderIsOpen(Folder) then
    Result := FmtMessage(CustomMessage('FolderOpenToOthers'), [Folder])
  else
    Result := ProblemAbove(Folder);
end;

{ Sees to it, before any file is copied, that only administrators and SYSTEM can change what goes in
  the folder. Says why when that can't be done. }
function PrepareFolder(const Folder: String): String;
var
  Parent: String;
begin
  Result := FolderProblem(Folder);
  if Result <> '' then
    Exit;
  if DirExists(Folder) then
  begin
    if not FolderIsOpen(Folder) then
      Exit;
    { It's empty. Whoever made it could still have it open, so it's replaced and not just locked. }
    RemoveDir(Folder);
  end;
  Parent := ExtractFileDir(Folder);
  while not DirExists(Parent) and (Parent <> ExtractFileDir(Parent)) do
    Parent := ExtractFileDir(Parent);
  { Under a folder like Program Files the new one gets the right rights by itself. }
  if not DirExists(Folder) and not OthersCanChange(SecurityOf(Parent, True)) then
    Exit;
  if not MakeLockedFolder(Folder) or FolderIsOpen(Folder) then
    Result := FmtMessage(CustomMessage('FolderNotLocked'), [Folder]);
end;

{ An update goes where the app already is without asking, unless that folder isn't safe. }
<event('ShouldSkipPage')>
function SkipFolderPageForUpdates(PageID: Integer): Boolean;
begin
  Result := (PageID = wpSelectDir) and (WizardForm.PrevAppDir <> '')
    and (FolderProblem(RemoveBackslashUnlessRoot(WizardDirValue)) = '');
end;

<event('NextButtonClick')>
function CheckFolderPage(CurPageID: Integer): Boolean;
var
  Problem: String;
begin
  Result := True;
  if CurPageID <> wpSelectDir then
    Exit;
  Problem := FolderProblem(RemoveBackslashUnlessRoot(WizardDirValue));
  Result := Problem = '';
  if not Result then
    SuppressibleMsgBox(Problem, mbError, MB_OK, IDOK);
end;

{ The last step before files are copied. An update that skipped the folder page is checked here too. }
<event('PrepareToInstall')>
function PrepareInstallFolder(var NeedsRestart: Boolean): String;
begin
  Result := PrepareFolder(ExpandConstant('{app}'));
end;
