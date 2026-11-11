using Basalt.Shell.ViewModels;
using Basalt.Workspace;

namespace Basalt.Tests;

public sealed class WordProcessorDesignerTests
{
    [Theory]
    [InlineData("DocumentForm", "editor")]
    [InlineData("SearchForm", "queryBox")]
    public void SampleFormsExposeEditableDesignerControls(string formName, string controlName)
    {
        var directory = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(directory, "Basalt.slnx")))
            directory = Path.GetDirectoryName(directory)
                ?? throw new DirectoryNotFoundException("The repository root was not found.");

        var projectDirectory = Path.Combine(directory, "samples", "WindowsWordProcessor");
        var designerPath = Path.Combine(projectDirectory, formName + ".Designer.vb");
        Assert.True(File.Exists(designerPath), "The form must have a designer companion.");

        var explorer = new SolutionExplorerViewModel();
        explorer.Load(Path.Combine(projectDirectory, "WindowsWordProcessor.vbproj"));
        var form = Assert.Single(explorer.Roots[0].Children, node => node.Name == formName + ".vb");
        Assert.Equal(designerPath, form.DesignerPath);
        Assert.Contains(form.Children, node => node.Name == formName + ".resx");

        var designer = new WinFormsDesignerDocument(File.ReadAllText(designerPath));
        Assert.Contains(designer.Controls, control => control.Name == controlName);

        var changed = designer.SetProperty(controlName, "TabIndex", "7");
        var reopened = new WinFormsDesignerDocument(changed);
        var editedControl = Assert.Single(reopened.Controls, control => control.Name == controlName);
        Assert.Equal("7", editedControl.Properties["TabIndex"]);
    }
}
