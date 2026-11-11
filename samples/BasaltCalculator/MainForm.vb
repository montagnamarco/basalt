Imports System.Globalization

Public Partial Class MainForm
    Private ReadOnly engine As New CalculatorEngine()
    Private ReadOnly display As New TextBox()
    Private ReadOnly history As New ListBox()
    Private ReadOnly status As New Label()
    Private leftOperand As Decimal
    Private pendingOperation As String = ""
    Private startNewEntry As Boolean = True
    Private hasRightOperand As Boolean

    Public Sub New()
        InitializeComponent()
        Text = "Basalt Calculator"
        ClientSize = New Size(680, 470)
        MinimumSize = New Size(700, 510)
        BuildControls()
    End Sub

    Private Sub BuildControls()
        display.SetBounds(20, 20, 350, 42)
        display.Text = "0"
        display.TextAlign = HorizontalAlignment.Right
        display.ReadOnly = True
        display.Font = New Font("Arial", 20)
        Controls.Add(display)

        Dim captions = {"MC", "MR", "M+", "C", "7", "8", "9", "/", "4", "5", "6", "*", "1", "2", "3", "-", "+/-", "0", ".", "+", "sqrt", "x²", "1/x", "="}
        For buttonIndex As Integer = 0 To captions.Length - 1
            Dim caption = captions(buttonIndex)
            Dim command As New Button() With {.Text = caption, .TabIndex = buttonIndex}
            command.SetBounds(20 + buttonIndex Mod 4 * 89, 80 + buttonIndex \ 4 * 53, 83, 46)
            AddHandler command.Click, Sub() ExecuteCommand(caption)
            Controls.Add(command)
        Next

        history.SetBounds(390, 20, 270, 375)
        AddHandler history.DoubleClick, Sub() RecallHistory()
        Controls.Add(history)

        status.SetBounds(20, 410, 640, 35)
        status.Text = "Ready. Double-click history to recall a result."
        Controls.Add(status)
    End Sub

    Public Sub ExecuteCommand(command As String)
        Try
            If "0123456789.".Contains(command) AndAlso command.Length = 1 Then
                EnterDigit(command)
                Return
            End If

            Dim value = Decimal.Parse(display.Text, CultureInfo.InvariantCulture)
            Select Case command
                Case "C"
                    pendingOperation = ""
                    hasRightOperand = False
                    ShowValue(0D)
                Case "MC"
                    engine.Memory = 0D
                Case "MR"
                    ShowValue(engine.Memory)
                Case "M+"
                    engine.Memory += value
                    startNewEntry = True
                Case "+/-"
                    ShowValue(-value)
                Case "sqrt"
                    If value < 0D Then
                        Throw New ArithmeticException("Square root requires a nonnegative value.")
                    End If
                    ShowValue(CDec(Math.Sqrt(CDbl(value))))
                Case "x²"
                    ShowValue(value * value)
                Case "1/x"
                    ShowValue(engine.Calculate(1D, "/", value))
                Case "="
                    CompleteOperation(value)
                Case Else
                    If pendingOperation <> "" AndAlso hasRightOperand Then
                        CompleteOperation(value)
                    End If
                    leftOperand = Decimal.Parse(display.Text, CultureInfo.InvariantCulture)
                    pendingOperation = command
                    hasRightOperand = False
                    startNewEntry = True
            End Select

            status.Text = "Memory: " & CalculatorEngine.Format(engine.Memory)
        Catch failure As Exception When TypeOf failure Is ArithmeticException OrElse TypeOf failure Is FormatException
            status.Text = failure.Message
            pendingOperation = ""
            hasRightOperand = False
            startNewEntry = True
        End Try
    End Sub

    Private Sub EnterDigit(digit As String)
        If startNewEntry Then
            display.Text = "0"
            startNewEntry = False
        End If

        If digit = "." AndAlso display.Text.Contains(".") Then
            Return
        End If

        If display.Text = "0" AndAlso digit <> "." Then
            display.Text = digit
        ElseIf display.Text.Length < 24 Then
            display.Text &= digit
        End If

        hasRightOperand = pendingOperation <> ""
    End Sub

    Private Sub CompleteOperation(rightOperand As Decimal)
        If pendingOperation = "" Then
            Return
        End If

        Dim result = engine.Calculate(leftOperand, pendingOperation, rightOperand)
        history.Items.Add(CalculatorEngine.Format(leftOperand) & " " & pendingOperation & " " & CalculatorEngine.Format(rightOperand) & " = " & CalculatorEngine.Format(result))
        pendingOperation = ""
        hasRightOperand = False
        ShowValue(result)
    End Sub

    Private Sub ShowValue(value As Decimal)
        display.Text = CalculatorEngine.Format(value)
        startNewEntry = True
        hasRightOperand = pendingOperation <> ""
    End Sub

    Private Sub RecallHistory()
        If history.SelectedItem Is Nothing Then
            Return
        End If

        Dim entry = history.SelectedItem.ToString()
        ShowValue(Decimal.Parse(entry.Substring(entry.LastIndexOf("="c) + 1).Trim(), CultureInfo.InvariantCulture))
    End Sub
End Class
