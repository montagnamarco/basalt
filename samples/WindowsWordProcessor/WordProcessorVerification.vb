Imports System
Imports System.Collections.Generic
Imports System.Drawing
Imports System.IO
Imports System.Windows.Forms

Public Module WordProcessorVerification
    Public Function Run(ByRef report As String) As Boolean
        Dim results As New List(Of String)()
        Dim succeeded = True
        Dim temporaryDirectory = Path.Combine(Path.GetTempPath(), "basalt-word-processor-" & Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(temporaryDirectory)

        Try
            RunCase("UTF-8 text save and load", Sub() VerifyTextRoundTrip(temporaryDirectory), results, succeeded)
            RunCase("independent document windows", Sub() VerifyWindowIndependence(temporaryDirectory), results, succeeded)
            RunCase("RTF bold round trip", Sub() VerifyRtfRoundTrip(temporaryDirectory), results, succeeded)
        Finally
            Directory.Delete(temporaryDirectory, True)
        End Try

        report = String.Join(Environment.NewLine, results)
        Return succeeded
    End Function

    Private Sub RunCase(caseName As String, verification As Action, results As List(Of String), ByRef succeeded As Boolean)
        Try
            verification()
            results.Add("PASS: " & caseName)
        Catch failure As Exception
            succeeded = False
            results.Add("FAIL: " & caseName & " - " & failure.Message)
        End Try
    End Sub

    Private Sub VerifyTextRoundTrip(directory As String)
        Dim documentPath = System.IO.Path.Combine(directory, "roundtrip.txt")

        Using source As New DocumentForm()
            source.EditorControl.Text = "Caffè 文書"
            source.SaveDocumentToPath(documentPath)
        End Using

        Using loaded As New DocumentForm()
            loaded.OpenDocumentFromPath(documentPath)
            AssertEqual("Caffè 文書", loaded.EditorControl.Text)
        End Using
    End Sub

    Private Sub VerifyWindowIndependence(directory As String)
        Using applicationContext As New EditorApplicationContext(False)
            Dim firstDocument = applicationContext.CreateDocument(False)
            Dim secondDocument = applicationContext.CreateDocument(False)
            Dim firstPath = System.IO.Path.Combine(directory, "first.txt")
            Dim secondPath = System.IO.Path.Combine(directory, "second.txt")
            firstDocument.EditorControl.Text = "First window"
            secondDocument.EditorControl.Text = "Second window"
            firstDocument.SaveDocumentToPath(firstPath)
            secondDocument.SaveDocumentToPath(secondPath)
            firstDocument.Show()
            secondDocument.Show()
            Application.DoEvents()

            AssertEqual(2, applicationContext.DocumentCount)
            AssertEqual("First window", firstDocument.EditorControl.Text)
            AssertEqual("Second window", secondDocument.EditorControl.Text)

            firstDocument.EditorControl.Text = "Updated first window"
            AssertEqual("Second window", secondDocument.EditorControl.Text)
            firstDocument.SaveDocumentToPath(firstPath)

            firstDocument.Close()
            Application.DoEvents()
            AssertEqual(1, applicationContext.DocumentCount)
            secondDocument.Close()
            Application.DoEvents()
            AssertEqual(0, applicationContext.DocumentCount)
        End Using
    End Sub

    Private Sub VerifyRtfRoundTrip(directory As String)
        Dim documentPath = System.IO.Path.Combine(directory, "bold.rtf")

        Using source As New DocumentForm()
            source.EditorControl.Text = "Bold text"
            source.EditorControl.SelectAll()

            source.ToggleFontStyle(FontStyle.Bold)

            source.SaveDocumentToPath(documentPath)
        End Using

        Using loaded As New DocumentForm()
            loaded.OpenDocumentFromPath(documentPath)
            loaded.EditorControl.SelectAll()
            AssertEqual("Bold text", loaded.EditorControl.Text)

            Dim loadedFont = loaded.EditorControl.SelectionFont
            If loadedFont Is Nothing OrElse (loadedFont.Style And FontStyle.Bold) = 0 Then
                Throw New InvalidOperationException("The loaded text did not retain bold formatting.")
            End If
        End Using
    End Sub

    Private Sub AssertEqual(expected As String, actual As String)
        If actual <> expected Then
            Throw New InvalidOperationException("Expected '" & expected & "' but found '" & actual & "'.")
        End If
    End Sub

    Private Sub AssertEqual(expected As Integer, actual As Integer)
        If actual <> expected Then
            Throw New InvalidOperationException("Expected " & expected.ToString() & " documents but found " & actual.ToString() & ".")
        End If
    End Sub
End Module
