<Global.Microsoft.VisualBasic.CompilerServices.DesignerGenerated>
Public Partial Class MainForm
    Inherits Global.System.Windows.Forms.Form

    Private components As Global.System.ComponentModel.IContainer

    Protected Overrides Sub Dispose(disposing As Boolean)
        Try
            If disposing AndAlso components IsNot Nothing Then
                components.Dispose()
            End If
        Finally
            MyBase.Dispose(disposing)
        End Try
    End Sub

    <Global.System.Diagnostics.DebuggerStepThrough>
    Private Sub InitializeComponent()
        Me.components = New Global.System.ComponentModel.Container()
        Me.SuspendLayout()
        Me.AutoScaleDimensions = New Global.System.Drawing.SizeF(96.0F, 96.0F)
        Me.AutoScaleMode = Global.System.Windows.Forms.AutoScaleMode.Dpi
        Me.ClientSize = New Global.System.Drawing.Size(800, 500)
        Me.Name = "MainForm"
        Me.Text = "BasaltCalculator"
        Me.ResumeLayout(False)
    End Sub
End Class