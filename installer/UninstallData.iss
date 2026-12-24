#ifndef DataFolder
#define DataFolder "{commonappdata}\OpenNetLimit"
#endif

[Code]
{ The uninstaller's page about the rules, history and saved keys, which stay unless the box is
  checked. Included by OpenNetLimit.iss. A silent uninstall shows no page and keeps them. }
var
  RemoveData: Boolean;

{ Inno Setup has no pages for uninstalling, only the progress window. This one goes in that window
  before anything has been removed, and Cancel stops there. }
<event('InitializeUninstallProgressForm')>
procedure AskAboutData;
var
  Form: TUninstallProgressForm;
  Page: TNewNotebookPage;
  Where: TNewStaticText;
  Box: TNewCheckBox;
  Uninstall: TNewButton;
  Title, Description: String;
  CancelEnabled: Boolean;
  CancelResult, Answer: Integer;
begin
  if UninstallSilent or not DirExists(ExpandConstant('{#DataFolder}')) then
    Exit;
  Form := UninstallProgressForm;

  Page := TNewNotebookPage.Create(Form);
  Page.Notebook := Form.InnerNotebook;
  Page.Parent := Form.InnerNotebook;
  Page.Align := alClient;

  Where := TNewStaticText.Create(Form);
  Where.Parent := Page;
  Where.Left := Form.StatusLabel.Left;
  Where.Top := Form.StatusLabel.Top;
  Where.Width := Form.StatusLabel.Width;
  Where.AutoSize := False;
  Where.WordWrap := True;
  Where.Caption := FmtMessage(CustomMessage('DataWhere'), [ExpandConstant('{#DataFolder}')]);
  Where.AdjustHeight;

  Box := TNewCheckBox.Create(Form);
  Box.Parent := Page;
  Box.Left := Where.Left;
  Box.Top := Where.Top + Where.Height + ScaleY(12);
  Box.Width := Where.Width;
  Box.Height := ScaleY(20);
  Box.Caption := CustomMessage('DataRemove');

  Uninstall := TNewButton.Create(Form);
  Uninstall.Parent := Form.CancelButton.Parent;
  Uninstall.Width := Form.CancelButton.Width;
  Uninstall.Height := Form.CancelButton.Height;
  Uninstall.Left := Form.CancelButton.Left - Form.CancelButton.Width - ScaleX(10);
  Uninstall.Top := Form.CancelButton.Top;
  Uninstall.Anchors := Form.CancelButton.Anchors;
  Uninstall.Caption := CustomMessage('DataUninstall');
  Uninstall.ModalResult := mrOk;
  Uninstall.TabOrder := Form.CancelButton.TabOrder;

  Title := Form.PageNameLabel.Caption;
  Description := Form.PageDescriptionLabel.Caption;
  CancelEnabled := Form.CancelButton.Enabled;
  CancelResult := Form.CancelButton.ModalResult;
  Form.PageNameLabel.Caption := CustomMessage('DataTitle');
  Form.PageDescriptionLabel.Caption := CustomMessage('DataDescription');
  Form.CancelButton.Enabled := True;
  Form.CancelButton.ModalResult := mrCancel;
  Form.InnerNotebook.ActivePage := Page;

  Answer := Form.ShowModal;
  RemoveData := Box.Checked;

  { Back to the progress window it was. }
  Uninstall.Visible := False;
  Form.PageNameLabel.Caption := Title;
  Form.PageDescriptionLabel.Caption := Description;
  Form.CancelButton.Enabled := CancelEnabled;
  Form.CancelButton.ModalResult := CancelResult;
  Form.InnerNotebook.ActivePage := Form.InstallingPage;
  if Answer <> mrOk then
    Abort;
end;

{ onl does it, since it checks the folder and can ask the service for the saved keys, which Windows
  keeps where only the service gets at them. So this comes before the service is stopped and removed. }
<event('CurUninstallStepChanged')>
procedure RemoveDataFirst(CurUninstallStep: TUninstallStep);
var
  ExitCode: Integer;
  Message: String;
begin
  if (CurUninstallStep <> usUninstall) or not RemoveData then
    Exit;
  if not Exec(ExpandConstant('{app}\onl.exe'), 'data remove', '', SW_HIDE, ewWaitUntilTerminated, ExitCode) then
    ExitCode := -1;
  Log(Format('onl data remove exited with %d', [ExitCode]));
  if ExitCode = 0 then
    Exit;
  if ExitCode = 2 then
    Message := CustomMessage('DataKeyLeft')
  else
    Message := FmtMessage(CustomMessage('DataLeft'), [ExpandConstant('{#DataFolder}')]);
  SuppressibleMsgBox(Message, mbError, MB_OK, IDOK);
end;
