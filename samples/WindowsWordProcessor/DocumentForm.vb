Imports System
Imports System.Drawing
Imports System.IO
Imports System.Text
Imports System.Windows.Forms

Public Partial Class DocumentForm

    Private ReadOnly newDocumentRequested As Action
    Private currentPath As String = ""
    Private isDirty As Boolean
    Private isLoading As Boolean

    Public Sub New()
        InitializeComponent()
        WireCommands()
        UpdateTitle()
        UpdateWordCount()
    End Sub

    Public Sub New(createDocument As Action)
        Me.New()
        newDocumentRequested = createDocument
    End Sub

    Public ReadOnly Property EditorControl As RichTextBox
        Get
            Return editor
        End Get
    End Property

    Public ReadOnly Property IsDocumentDirty As Boolean
        Get
            Return isDirty
        End Get
    End Property

    Public Sub OpenDocumentFromPath(path As String)
        Dim fileType = GetFileType(path)
        isLoading = True

        Try
            If fileType = RichTextBoxStreamType.PlainText Then
                editor.Text = File.ReadAllText(path, New UTF8Encoding(False, True))
            Else
                editor.LoadFile(path, fileType)
            End If
        Finally
            isLoading = False
        End Try

        currentPath = System.IO.Path.GetFullPath(path)
        isDirty = False
        UpdateTitle()
        UpdateWordCount()
    End Sub

    Public Sub SaveDocumentToPath(path As String)
        Dim fileType = GetFileType(path)
        If fileType = RichTextBoxStreamType.PlainText Then
            File.WriteAllText(path, editor.Text, New UTF8Encoding(False, True))
        Else
            editor.SaveFile(path, fileType)
        End If

        currentPath = System.IO.Path.GetFullPath(path)
        isDirty = False
        UpdateTitle()
    End Sub

    Public Function SaveDocument() As Boolean
        If currentPath.Length = 0 Then
            Return SaveDocumentAs()
        End If

        Try
            If Not ConfirmSaveFormat(currentPath) Then
                Return False
            End If

            SaveDocumentToPath(currentPath)
            Return True
        Catch failure As Exception
            ShowFileError("Could not save the document.", failure)
            Return False
        End Try
    End Function

    Public Function SaveDocumentAs() As Boolean
        Using dialog As New SaveFileDialog()
            dialog.Title = "Save document"
            dialog.Filter = "Text files (*.txt)|*.txt|Rich Text Format (*.rtf)|*.rtf"
            dialog.DefaultExt = "txt"
            dialog.AddExtension = True

            If dialog.ShowDialog(Me) <> DialogResult.OK Then
                Return False
            End If

            Try
                If Not ConfirmSaveFormat(dialog.FileName) Then
                    Return False
                End If

                SaveDocumentToPath(dialog.FileName)
                Return True
            Catch failure As Exception
                ShowFileError("Could not save the document.", failure)
                Return False
            End Try
        End Using
    End Function

    Private Function ConfirmSaveFormat(path As String) As Boolean
        If GetFileType(path) <> RichTextBoxStreamType.PlainText Then
            Return True
        End If

        Dim choice = MessageBox.Show(Me,
            "Plain text cannot preserve formatting. Save as TXT? Choose No and use Save As with RTF to preserve formatting.",
            "Plain text format", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2)
        Return choice = DialogResult.Yes
    End Function

    Public Sub ToggleFontStyle(style As FontStyle)
        Dim selectedFont = editor.SelectionFont
        If selectedFont Is Nothing Then
            selectedFont = editor.Font
        End If

        Dim currentStyle = selectedFont.Style
        Dim updatedStyle As FontStyle
        If (currentStyle And style) = style Then
            updatedStyle = currentStyle And Not style
        Else
            updatedStyle = currentStyle Or style
        End If

        Using updatedFont As New Font(selectedFont.FontFamily, selectedFont.Size, updatedStyle)
            editor.SelectionFont = updatedFont
        End Using

        isDirty = True
        UpdateTitle()
    End Sub

    Private Sub WireCommands()
        AddHandler newMenuItem.Click, AddressOf CreateDocument
        AddHandler openMenuItem.Click, AddressOf OpenDocumentWithDialog
        AddHandler saveMenuItem.Click, AddressOf SaveDocumentFromMenu
        AddHandler saveAsMenuItem.Click, AddressOf SaveDocumentAsFromMenu

        AddHandler undoMenuItem.Click, AddressOf UndoEdit
        AddHandler cutMenuItem.Click, AddressOf CutSelection
        AddHandler copyMenuItem.Click, AddressOf CopySelection
        AddHandler pasteMenuItem.Click, AddressOf PasteSelection
        AddHandler selectAllMenuItem.Click, AddressOf SelectAllText
        AddHandler findMenuItem.Click, AddressOf ShowSearch

        AddHandler boldMenuItem.Click, AddressOf ToggleBold
        AddHandler italicMenuItem.Click, AddressOf ToggleItalic
        AddHandler wordWrapMenuItem.Click, AddressOf ToggleWordWrap

        AddHandler editor.TextChanged, AddressOf OnEditorTextChanged
        AddHandler FormClosing, AddressOf ConfirmClose
    End Sub

    Private Sub CreateDocument(sender As Object, eventArgs As EventArgs)
        newDocumentRequested?.Invoke()
    End Sub

    Private Sub OpenDocumentWithDialog(sender As Object, eventArgs As EventArgs)
        Using dialog As New OpenFileDialog()
            dialog.Title = "Open document"
            dialog.Filter = "Text and rich text files (*.txt;*.rtf)|*.txt;*.rtf|Text files (*.txt)|*.txt|Rich Text Format (*.rtf)|*.rtf"

            If dialog.ShowDialog(Me) <> DialogResult.OK Then
                Return
            End If

            If Not ConfirmDiscardOrSave() Then
                Return
            End If

            Try
                OpenDocumentFromPath(dialog.FileName)
            Catch failure As Exception
                ShowFileError("Could not open the document.", failure)
            End Try
        End Using
    End Sub

    Private Sub SaveDocumentFromMenu(sender As Object, eventArgs As EventArgs)
        SaveDocument()
    End Sub

    Private Sub SaveDocumentAsFromMenu(sender As Object, eventArgs As EventArgs)
        SaveDocumentAs()
    End Sub

    Private Sub ToggleBold(sender As Object, eventArgs As EventArgs)
        ToggleFontStyle(FontStyle.Bold)
    End Sub

    Private Sub ToggleItalic(sender As Object, eventArgs As EventArgs)
        ToggleFontStyle(FontStyle.Italic)
    End Sub

    Private Sub ToggleWordWrap(sender As Object, eventArgs As EventArgs)
        editor.WordWrap = wordWrapMenuItem.Checked
    End Sub

    Private Sub UndoEdit(sender As Object, eventArgs As EventArgs)
        If editor.CanUndo Then
            editor.Undo()
        End If
    End Sub

    Private Sub CutSelection(sender As Object, eventArgs As EventArgs)
        editor.Cut()
    End Sub

    Private Sub CopySelection(sender As Object, eventArgs As EventArgs)
        editor.Copy()
    End Sub

    Private Sub PasteSelection(sender As Object, eventArgs As EventArgs)
        editor.Paste()
    End Sub

    Private Sub SelectAllText(sender As Object, eventArgs As EventArgs)
        editor.SelectAll()
    End Sub

    Private Sub ShowSearch(sender As Object, eventArgs As EventArgs)
        Using searchForm As New SearchForm(editor)
            searchForm.ShowDialog(Me)
        End Using
    End Sub

    Private Sub OnEditorTextChanged(sender As Object, eventArgs As EventArgs)
        If Not isLoading Then
            isDirty = True
            UpdateTitle()
        End If

        UpdateWordCount()
    End Sub

    Private Sub UpdateWordCount()
        Dim words = editor.Text.Split(New Char() {" "c, ControlChars.Cr, ControlChars.Lf, ControlChars.Tab}, StringSplitOptions.RemoveEmptyEntries)
        statusLabel.Text = "Words: " & words.Length.ToString()
    End Sub

    Private Sub UpdateTitle()
        Dim documentName = If(currentPath.Length = 0, "Untitled", System.IO.Path.GetFileName(currentPath))
        Dim dirtyMarker = If(isDirty, "*", "")
        Text = dirtyMarker & documentName & " - Word Processor"
    End Sub

    Private Sub ConfirmClose(sender As Object, eventArgs As FormClosingEventArgs)
        eventArgs.Cancel = Not ConfirmDiscardOrSave()
    End Sub

    Private Function ConfirmDiscardOrSave() As Boolean
        If Not isDirty Then
            Return True
        End If

        Dim choice = MessageBox.Show(Me, "Save changes before closing?", "Unsaved changes", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning)
        If choice = DialogResult.Cancel Then
            Return False
        End If

        If choice = DialogResult.No Then
            Return True
        End If

        Return SaveDocument()
    End Function

    Private Shared Function GetFileType(path As String) As RichTextBoxStreamType
        Dim extension = System.IO.Path.GetExtension(path)
        If String.Equals(extension, ".txt", StringComparison.OrdinalIgnoreCase) Then
            Return RichTextBoxStreamType.PlainText
        End If

        If String.Equals(extension, ".rtf", StringComparison.OrdinalIgnoreCase) Then
            Return RichTextBoxStreamType.RichText
        End If

        Throw New NotSupportedException("Choose a .txt or .rtf file. DOCX is not supported.")
    End Function

    Private Sub ShowFileError(message As String, failure As Exception)
        MessageBox.Show(Me, message & Environment.NewLine & failure.Message, "Word Processor", MessageBoxButtons.OK, MessageBoxIcon.Error)
    End Sub
End Class
