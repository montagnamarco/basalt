Imports System
Imports System.IO
Imports System.Windows.Forms

Module Program
    <STAThread>
    Sub Main(args As String())
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2)
        Application.EnableVisualStyles()
        Application.SetCompatibleTextRenderingDefault(False)

        If args.Length > 0 AndAlso args(0) = "--self-test" Then
            RunSelfTest(args)
            Return
        End If

        Application.Run(New EditorApplicationContext())
    End Sub

    Private Sub RunSelfTest(args As String())
        If args.Length > 2 Then
            Console.Error.WriteLine("Usage: WordProcessor --self-test [report-path]")
            Environment.ExitCode = 2
            Return
        End If

        Dim report As String = Nothing
        Dim succeeded = WordProcessorVerification.Run(report)

        If args.Length = 2 Then
            Try
                File.WriteAllText(args(1), report & Environment.NewLine)
            Catch failure As Exception
                Console.Error.WriteLine("Could not write self-test report: " & failure.Message)
                Environment.ExitCode = 1
                Return
            End Try
        End If

        Console.WriteLine(report)
        Environment.ExitCode = If(succeeded, 0, 1)
    End Sub
End Module
