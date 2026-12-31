[Code]
{ The file a service's ImagePath runs: what's in its quotes, or everything up to the first .exe. }
function ProgramOf(Image: String): String;
var
  At: Integer;
begin
  Image := Trim(Image);
  if Copy(Image, 1, 1) = '"' then
  begin
    Delete(Image, 1, 1);
    At := Pos('"', Image);
    if At > 0 then
      Image := Copy(Image, 1, At - 1);
  end
  else
  begin
    At := Pos('.exe', LowerCase(Image));
    if At > 0 then
      Image := Copy(Image, 1, At + 3);
  end;
  Result := Image;
end;

{ What a path is in single quotes for PowerShell. }
function PowerShellText(Text: String): String;
begin
  StringChangeEx(Text, '''', '''''', True);
  Result := '''' + Text + '''';
end;

{ The file a service runs, from its ImagePath, when it belongs to another program: one that calls
  itself something else, or has no version resource at all. Every OpenNetLimit.Service.exe through
  1.3.1 calls itself OpenNetLimit.Service, and later ones OpenNetLimit. Nothing when it's ours, the
  file is gone, or Windows PowerShell couldn't read it, so a PC that blocks PowerShell still updates. }
function ForeignProgram(const Image: String): String;
var
  FileName, Answer: String;
  Product: AnsiString;
  ExitCode: Integer;
begin
  Result := '';
  FileName := ProgramOf(Image);
  if (FileName = '') or not FileExists(FileName) then
    Exit;
  Answer := ExpandConstant('{tmp}\service-product.txt');
  DeleteFile(Answer);
  if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -NonInteractive -Command "[IO.File]::WriteAllText(' + PowerShellText(Answer)
      + ', [Diagnostics.FileVersionInfo]::GetVersionInfo(' + PowerShellText(FileName) + ').ProductName)"',
    '', SW_HIDE, ewWaitUntilTerminated, ExitCode) or not LoadStringFromFile(Answer, Product) then
  begin
    Log('Could not read what ' + FileName + ' calls itself.');
    Exit;
  end;
  Product := Trim(Product);
  Log(FileName + ' calls itself "' + Product + '".');
  if (CompareText(Product, 'OpenNetLimit.Service') <> 0) and (CompareText(Product, 'OpenNetLimit') <> 0) then
    Result := FileName;
end;
