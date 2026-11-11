<Global.Microsoft.VisualBasic.CompilerServices.DesignerGenerated>
Public Partial Class SearchForm
    Inherits Global.System.Windows.Forms.Form

    Private components As Global.System.ComponentModel.IContainer

    Friend WithEvents queryBox As Global.System.Windows.Forms.TextBox
    Friend WithEvents findButton As Global.System.Windows.Forms.Button
    Friend WithEvents statusLabel As Global.System.Windows.Forms.Label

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
        Me.queryBox = New Global.System.Windows.Forms.TextBox()
        Me.findButton = New Global.System.Windows.Forms.Button()
        Me.statusLabel = New Global.System.Windows.Forms.Label()
        Me.SuspendLayout()

        Me.queryBox.Name = "queryBox"
        Me.queryBox.Location = New Global.System.Drawing.Point(12, 12)
        Me.queryBox.Size = New Global.System.Drawing.Size(270, 28)
        Me.queryBox.TabIndex = 0

        Me.findButton.Name = "findButton"
        Me.findButton.Text = "Find next"
        Me.findButton.Location = New Global.System.Drawing.Point(292, 10)
        Me.findButton.Size = New Global.System.Drawing.Size(86, 30)
        Me.findButton.TabIndex = 1

        Me.statusLabel.Name = "statusLabel"
        Me.statusLabel.Location = New Global.System.Drawing.Point(12, 48)
        Me.statusLabel.Size = New Global.System.Drawing.Size(366, 24)
        Me.statusLabel.TabIndex = 2

        Me.Name = "SearchForm"
        Me.Text = "Find"
        Me.ClientSize = New Global.System.Drawing.Size(390, 105)
        Me.FormBorderStyle = Global.System.Windows.Forms.FormBorderStyle.FixedDialog
        Me.StartPosition = Global.System.Windows.Forms.FormStartPosition.CenterParent
        Me.MinimizeBox = False
        Me.MaximizeBox = False
        Me.ShowInTaskbar = False
        Me.AutoScaleMode = Global.System.Windows.Forms.AutoScaleMode.Font
        Me.AutoScaleDimensions = New Global.System.Drawing.SizeF(7.0F, 15.0F)
        Me.AcceptButton = Me.findButton

        Me.Controls.Add(Me.queryBox)
        Me.Controls.Add(Me.findButton)
        Me.Controls.Add(Me.statusLabel)
        Me.ResumeLayout(False)
        Me.PerformLayout()
    End Sub
End Class
