Imports System.Globalization

Public Class CalculatorEngine
    Public Property Memory As Decimal

    Public Function Calculate(leftOperand As Decimal, operation As String, rightOperand As Decimal) As Decimal
        Select Case operation
            Case "+"
                Return leftOperand + rightOperand
            Case "-"
                Return leftOperand - rightOperand
            Case "*"
                Return leftOperand * rightOperand
            Case "/"
                If rightOperand = 0D Then
                    Throw New DivideByZeroException("Cannot divide by zero.")
                End If

                Return leftOperand / rightOperand
            Case Else
                Throw New ArgumentException("Choose an operation.")
        End Select
    End Function

    Public Shared Function Format(value As Decimal) As String
        Return value.ToString("G", CultureInfo.InvariantCulture)
    End Function
End Class
