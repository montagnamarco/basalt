Imports System.Collections.Generic
Imports System.Windows.Forms

Public Class EditorApplicationContext
    Inherits ApplicationContext

    Private ReadOnly documents As New List(Of DocumentForm)()

    Public Sub New(Optional showInitialDocument As Boolean = True)
        If showInitialDocument Then
            CreateDocument()
        End If
    End Sub

    Public ReadOnly Property DocumentCount As Integer
        Get
            Return documents.Count
        End Get
    End Property

    Public Function CreateDocument(Optional showImmediately As Boolean = True) As DocumentForm
        Dim document As New DocumentForm(AddressOf OpenNewDocument)
        AddHandler document.FormClosed, AddressOf OnDocumentClosed
        documents.Add(document)

        If showImmediately Then
            document.Show()
        End If

        Return document
    End Function

    Public Function OpenDocument(path As String) As DocumentForm
        Dim document = CreateDocument(False)

        Try
            document.OpenDocumentFromPath(path)
            document.Show()
            Return document
        Catch
            RemoveHandler document.FormClosed, AddressOf OnDocumentClosed
            documents.Remove(document)
            document.Dispose()
            Throw
        End Try
    End Function

    Private Sub OpenNewDocument()
        CreateDocument()
    End Sub

    Private Sub OnDocumentClosed(sender As Object, eventArgs As FormClosedEventArgs)
        Dim document = DirectCast(sender, DocumentForm)
        RemoveHandler document.FormClosed, AddressOf OnDocumentClosed
        documents.Remove(document)

        If documents.Count = 0 Then
            ExitThread()
        End If
    End Sub

    Protected Overrides Sub Dispose(disposing As Boolean)
        If disposing Then
            For Each document As DocumentForm In documents.ToArray()
                RemoveHandler document.FormClosed, AddressOf OnDocumentClosed
                If Not document.IsDisposed Then
                    document.Dispose()
                End If
            Next

            documents.Clear()
        End If

        MyBase.Dispose(disposing)
    End Sub
End Class
