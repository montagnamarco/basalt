<Global.Microsoft.VisualBasic.CompilerServices.DesignerGenerated>
Public Partial Class DocumentForm
    Inherits Global.System.Windows.Forms.Form

    Private components As Global.System.ComponentModel.IContainer

    Friend WithEvents editor As Global.System.Windows.Forms.RichTextBox
    Friend WithEvents menuBar As Global.System.Windows.Forms.MenuStrip
    Friend WithEvents statusBar As Global.System.Windows.Forms.StatusStrip
    Friend WithEvents statusLabel As Global.System.Windows.Forms.ToolStripStatusLabel
    Friend WithEvents fileMenu As Global.System.Windows.Forms.ToolStripMenuItem
    Friend WithEvents editMenu As Global.System.Windows.Forms.ToolStripMenuItem
    Friend WithEvents formatMenu As Global.System.Windows.Forms.ToolStripMenuItem
    Friend WithEvents newMenuItem As Global.System.Windows.Forms.ToolStripMenuItem
    Friend WithEvents openMenuItem As Global.System.Windows.Forms.ToolStripMenuItem
    Friend WithEvents saveMenuItem As Global.System.Windows.Forms.ToolStripMenuItem
    Friend WithEvents saveAsMenuItem As Global.System.Windows.Forms.ToolStripMenuItem
    Friend WithEvents undoMenuItem As Global.System.Windows.Forms.ToolStripMenuItem
    Friend WithEvents cutMenuItem As Global.System.Windows.Forms.ToolStripMenuItem
    Friend WithEvents copyMenuItem As Global.System.Windows.Forms.ToolStripMenuItem
    Friend WithEvents pasteMenuItem As Global.System.Windows.Forms.ToolStripMenuItem
    Friend WithEvents selectAllMenuItem As Global.System.Windows.Forms.ToolStripMenuItem
    Friend WithEvents findMenuItem As Global.System.Windows.Forms.ToolStripMenuItem
    Friend WithEvents boldMenuItem As Global.System.Windows.Forms.ToolStripMenuItem
    Friend WithEvents italicMenuItem As Global.System.Windows.Forms.ToolStripMenuItem
    Friend WithEvents wordWrapMenuItem As Global.System.Windows.Forms.ToolStripMenuItem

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
        Me.editor = New Global.System.Windows.Forms.RichTextBox()
        Me.menuBar = New Global.System.Windows.Forms.MenuStrip()
        Me.statusBar = New Global.System.Windows.Forms.StatusStrip()
        Me.statusLabel = New Global.System.Windows.Forms.ToolStripStatusLabel()
        Me.fileMenu = New Global.System.Windows.Forms.ToolStripMenuItem()
        Me.editMenu = New Global.System.Windows.Forms.ToolStripMenuItem()
        Me.formatMenu = New Global.System.Windows.Forms.ToolStripMenuItem()
        Me.newMenuItem = New Global.System.Windows.Forms.ToolStripMenuItem()
        Me.openMenuItem = New Global.System.Windows.Forms.ToolStripMenuItem()
        Me.saveMenuItem = New Global.System.Windows.Forms.ToolStripMenuItem()
        Me.saveAsMenuItem = New Global.System.Windows.Forms.ToolStripMenuItem()
        Me.undoMenuItem = New Global.System.Windows.Forms.ToolStripMenuItem()
        Me.cutMenuItem = New Global.System.Windows.Forms.ToolStripMenuItem()
        Me.copyMenuItem = New Global.System.Windows.Forms.ToolStripMenuItem()
        Me.pasteMenuItem = New Global.System.Windows.Forms.ToolStripMenuItem()
        Me.selectAllMenuItem = New Global.System.Windows.Forms.ToolStripMenuItem()
        Me.findMenuItem = New Global.System.Windows.Forms.ToolStripMenuItem()
        Me.boldMenuItem = New Global.System.Windows.Forms.ToolStripMenuItem()
        Me.italicMenuItem = New Global.System.Windows.Forms.ToolStripMenuItem()
        Me.wordWrapMenuItem = New Global.System.Windows.Forms.ToolStripMenuItem()
        Me.SuspendLayout()

        Me.editor.Name = "editor"
        Me.editor.Dock = Global.System.Windows.Forms.DockStyle.Fill
        Me.editor.Font = New Global.System.Drawing.Font("Arial", 11.0F)
        Me.editor.TabIndex = 0
        Me.editor.WordWrap = True

        Me.menuBar.Name = "menuBar"
        Me.menuBar.Dock = Global.System.Windows.Forms.DockStyle.Top
        Me.menuBar.TabIndex = 1

        Me.statusBar.Name = "statusBar"
        Me.statusBar.Dock = Global.System.Windows.Forms.DockStyle.Bottom
        Me.statusBar.TabIndex = 2

        Me.statusLabel.Name = "statusLabel"
        Me.statusLabel.Text = "Words: 0"

        Me.fileMenu.Name = "fileMenu"
        Me.fileMenu.Text = "File"

        Me.editMenu.Name = "editMenu"
        Me.editMenu.Text = "Edit"

        Me.formatMenu.Name = "formatMenu"
        Me.formatMenu.Text = "Format"

        Me.newMenuItem.Name = "newMenuItem"
        Me.newMenuItem.Text = "New"
        Me.newMenuItem.ShortcutKeys = Global.System.Windows.Forms.Keys.Control Or Global.System.Windows.Forms.Keys.N

        Me.openMenuItem.Name = "openMenuItem"
        Me.openMenuItem.Text = "Open..."
        Me.openMenuItem.ShortcutKeys = Global.System.Windows.Forms.Keys.Control Or Global.System.Windows.Forms.Keys.O

        Me.saveMenuItem.Name = "saveMenuItem"
        Me.saveMenuItem.Text = "Save"
        Me.saveMenuItem.ShortcutKeys = Global.System.Windows.Forms.Keys.Control Or Global.System.Windows.Forms.Keys.S

        Me.saveAsMenuItem.Name = "saveAsMenuItem"
        Me.saveAsMenuItem.Text = "Save As..."
        Me.saveAsMenuItem.ShortcutKeys = Global.System.Windows.Forms.Keys.Control Or Global.System.Windows.Forms.Keys.Shift Or Global.System.Windows.Forms.Keys.S

        Me.undoMenuItem.Name = "undoMenuItem"
        Me.undoMenuItem.Text = "Undo"
        Me.undoMenuItem.ShortcutKeys = Global.System.Windows.Forms.Keys.Control Or Global.System.Windows.Forms.Keys.Z

        Me.cutMenuItem.Name = "cutMenuItem"
        Me.cutMenuItem.Text = "Cut"
        Me.cutMenuItem.ShortcutKeys = Global.System.Windows.Forms.Keys.Control Or Global.System.Windows.Forms.Keys.X

        Me.copyMenuItem.Name = "copyMenuItem"
        Me.copyMenuItem.Text = "Copy"
        Me.copyMenuItem.ShortcutKeys = Global.System.Windows.Forms.Keys.Control Or Global.System.Windows.Forms.Keys.C

        Me.pasteMenuItem.Name = "pasteMenuItem"
        Me.pasteMenuItem.Text = "Paste"
        Me.pasteMenuItem.ShortcutKeys = Global.System.Windows.Forms.Keys.Control Or Global.System.Windows.Forms.Keys.V

        Me.selectAllMenuItem.Name = "selectAllMenuItem"
        Me.selectAllMenuItem.Text = "Select All"
        Me.selectAllMenuItem.ShortcutKeys = Global.System.Windows.Forms.Keys.Control Or Global.System.Windows.Forms.Keys.A

        Me.findMenuItem.Name = "findMenuItem"
        Me.findMenuItem.Text = "Find..."
        Me.findMenuItem.ShortcutKeys = Global.System.Windows.Forms.Keys.Control Or Global.System.Windows.Forms.Keys.F

        Me.boldMenuItem.Name = "boldMenuItem"
        Me.boldMenuItem.Text = "Bold"
        Me.boldMenuItem.CheckOnClick = True

        Me.italicMenuItem.Name = "italicMenuItem"
        Me.italicMenuItem.Text = "Italic"
        Me.italicMenuItem.CheckOnClick = True

        Me.wordWrapMenuItem.Name = "wordWrapMenuItem"
        Me.wordWrapMenuItem.Text = "Word Wrap"
        Me.wordWrapMenuItem.CheckOnClick = True
        Me.wordWrapMenuItem.Checked = True

        Me.Name = "DocumentForm"
        Me.Text = "Untitled - Word Processor"
        Me.ClientSize = New Global.System.Drawing.Size(900, 650)
        Me.MinimumSize = New Global.System.Drawing.Size(500, 350)
        Me.AutoScaleMode = Global.System.Windows.Forms.AutoScaleMode.Font
        Me.AutoScaleDimensions = New Global.System.Drawing.SizeF(7.0F, 15.0F)
        Me.MainMenuStrip = Me.menuBar

        Me.menuBar.Items.Add(Me.fileMenu)
        Me.menuBar.Items.Add(Me.editMenu)
        Me.menuBar.Items.Add(Me.formatMenu)
        Me.fileMenu.DropDownItems.Add(Me.newMenuItem)
        Me.fileMenu.DropDownItems.Add(Me.openMenuItem)
        Me.fileMenu.DropDownItems.Add(Me.saveMenuItem)
        Me.fileMenu.DropDownItems.Add(Me.saveAsMenuItem)
        Me.editMenu.DropDownItems.Add(Me.undoMenuItem)
        Me.editMenu.DropDownItems.Add(Me.cutMenuItem)
        Me.editMenu.DropDownItems.Add(Me.copyMenuItem)
        Me.editMenu.DropDownItems.Add(Me.pasteMenuItem)
        Me.editMenu.DropDownItems.Add(Me.selectAllMenuItem)
        Me.editMenu.DropDownItems.Add(Me.findMenuItem)
        Me.formatMenu.DropDownItems.Add(Me.boldMenuItem)
        Me.formatMenu.DropDownItems.Add(Me.italicMenuItem)
        Me.formatMenu.DropDownItems.Add(Me.wordWrapMenuItem)
        Me.statusBar.Items.Add(Me.statusLabel)
        Me.Controls.Add(Me.editor)
        Me.Controls.Add(Me.statusBar)
        Me.Controls.Add(Me.menuBar)
        Me.ResumeLayout(False)
        Me.PerformLayout()
    End Sub
End Class
