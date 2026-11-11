Imports System
Imports System.Collections.Generic
Imports System.Windows.Forms

Public Module CalculatorVerification
    Public Function Run(ByRef report As String) As Boolean
        Dim results As New List(Of String)()
        Dim succeeded = True

        RunCase("arithmetic chaining", AddressOf VerifyArithmeticChaining, results, succeeded)
        RunCase("memory recall", AddressOf VerifyMemoryRecall, results, succeeded)
        RunCase("unary operation chaining", AddressOf VerifyUnaryOperationChaining, results, succeeded)
        RunCase("memory recall chaining", AddressOf VerifyMemoryRecallChaining, results, succeeded)
        RunCase("square root chaining", AddressOf VerifySquareRootChaining, results, succeeded)
        RunCase("zero division error", AddressOf VerifyZeroDivisionError, results, succeeded)
        RunCase("unary operations", AddressOf VerifyUnaryOperations, results, succeeded)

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

    Private Sub VerifyArithmeticChaining()
        Using form As New MainForm()
            ExecuteCommands(form, "2", "+", "3", "*", "4", "=")
            AssertDisplay(form, "20")
        End Using
    End Sub

    Private Sub VerifyMemoryRecall()
        Using form As New MainForm()
            ExecuteCommands(form, "1", "0", "M+", "C", "MR")
            AssertDisplay(form, "10")
        End Using
    End Sub

    Private Sub VerifyUnaryOperationChaining()
        Using form As New MainForm()
            ExecuteCommands(form, "2", "+", "3", "+/-", "*", "4", "=")
            AssertDisplay(form, "-4")
        End Using
    End Sub

    Private Sub VerifyMemoryRecallChaining()
        Using form As New MainForm()
            ExecuteCommands(form, "1", "0", "M+", "C", "MR", "C", "2", "+", "MR", "*", "4", "=")
            AssertDisplay(form, "48")
        End Using
    End Sub

    Private Sub VerifySquareRootChaining()
        Using form As New MainForm()
            ExecuteCommands(form, "2", "+", "9", "sqrt", "*", "4", "=")
            AssertDisplay(form, "20")
        End Using
    End Sub

    Private Sub VerifyZeroDivisionError()
        Using form As New MainForm()
            ExecuteCommands(form, "8", "/", "0", "=")
            AssertDisplay(form, "0")

            Dim statusControl = FindControl(Of Label)(form)
            If statusControl Is Nothing OrElse statusControl.Text <> "Cannot divide by zero." Then
                Throw New InvalidOperationException("The status control did not show the divide-by-zero error.")
            End If
        End Using
    End Sub

    Private Sub VerifyUnaryOperations()
        Using form As New MainForm()
            ExecuteCommands(form, "5", "+/-")
            AssertDisplay(form, "-5")

            ExecuteCommands(form, "C", "9", "sqrt")
            AssertDisplay(form, "3")

            ExecuteCommands(form, "C", "4", "x²")
            AssertDisplay(form, "16")

            ExecuteCommands(form, "C", "4", "1/x")
            AssertDisplay(form, "0.25")
        End Using
    End Sub

    Private Sub ExecuteCommands(form As MainForm, ParamArray commands As String())
        For Each command As String In commands
            form.ExecuteCommand(command)
        Next
    End Sub

    Private Sub AssertDisplay(form As MainForm, expected As String)
        Dim displayControl = FindControl(Of TextBox)(form)
        If displayControl Is Nothing Then
            Throw New InvalidOperationException("The display control was not found.")
        End If

        If displayControl.Text <> expected Then
            Throw New InvalidOperationException("Expected display " & expected & " but found " & displayControl.Text & ".")
        End If
    End Sub

    Private Function FindControl(Of T As Control)(form As MainForm) As T
        For Each control As Control In form.Controls
            If TypeOf control Is T Then
                Return DirectCast(control, T)
            End If
        Next

        Return Nothing
    End Function
End Module
