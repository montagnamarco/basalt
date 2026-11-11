Imports System
Imports System.Drawing
Imports System.Windows.Forms

Public Partial Class SearchForm

    Private ReadOnly editor As RichTextBox

    Public Sub New()
        InitializeComponent()
        AddHandler findButton.Click, AddressOf OnFindNext
    End Sub

    Public Sub New(targetEditor As RichTextBox)
        Me.New()
        editor = targetEditor
    End Sub

    Public Function FindNext() As Boolean
        If editor Is Nothing Then
            Return False
        End If

        If queryBox.Text.Length = 0 Then
            statusLabel.Text = "Enter text to find."
            Return False
        End If

        Dim start = editor.SelectionStart + editor.SelectionLength
        Dim position = editor.Find(queryBox.Text, start, RichTextBoxFinds.None)
        If position < 0 AndAlso start > 0 Then
            position = editor.Find(queryBox.Text, 0, start, RichTextBoxFinds.None)
        End If

        If position < 0 Then
            statusLabel.Text = "Text not found."
            Return False
        End If

        statusLabel.Text = "Found."
        editor.Focus()
        Return True
    End Function

    Private Sub OnFindNext(sender As Object, eventArgs As EventArgs)
        FindNext()
    End Sub
End Class
