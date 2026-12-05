using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Basalt.Core.Localization;
using Basalt.Core.Model;
using Basalt.Core.Services;
using Basalt.Designer;
using Basalt.Designer.Toolbox;
using Basalt.Shell;
using Basalt.Shell.Controls;
using Basalt.Shell.Docking;
using Basalt.Shell.ViewModels;
using Basalt.Workspace;

namespace Basalt.Tests;

/// <summary>
/// Drives the Avalonia XAML designer the way a real user does: a real
/// <see cref="MainWindow"/>, opened through <see cref="TestWindow"/>, with real
/// pointer gestures (MouseDown/MouseMove/MouseUp on screen pixels found through
/// <c>GetVisualDescendants</c>) and real keyboard input (KeyPress) on the design
/// surface, the Toolbox, the Element Tree and the Properties panel - not direct
/// calls into the handlers that <see cref="DesignSurfaceTests"/>,
/// <see cref="ElementTreeTests"/> and <see cref="XamlElementTreeSelectionTests"/>
/// already cover unit by unit.
/// </summary>
public sealed class UserJourneyXamlDesignerTests
{
    private const string ButtonXaml = """
        <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                Width="400" Height="300">
          <Canvas>
            <Button x:Name="GoButton" Canvas.Left="20" Canvas.Top="30" Width="80" Height="24" Content="Go" />
          </Canvas>
        </Window>
        """;

    private const string EmptyXaml = """
        <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                Width="400" Height="300">
          <Canvas />
        </Window>
        """;

    private const string NestedXaml = """
        <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                Width="400" Height="300">
          <Canvas>
            <StackPanel x:Name="Group" Canvas.Left="20" Canvas.Top="20" Width="200" Height="120">
              <Button x:Name="Inner" Content="Inner" />
            </StackPanel>
          </Canvas>
        </Window>
        """;

    private sealed class Fixture : IDisposable
    {
        public required TestWindow Host { get; init; }
        public required MainWindowViewModel Vm { get; init; }
        public required string Path { get; init; }
        public required string Root { get; init; }

        public EditorDocumentViewModel Document => Vm.OpenDocuments.Single(d => d.FilePath == Path);

        public void Dispose()
        {
            Host.Dispose();
            try { Directory.Delete(Root, true); } catch (IOException) { }
        }
    }

    private static async Task<Fixture> OpenAsync(string xaml, System.Text.Encoding? encoding = null)
    {
        var root = Directory.CreateTempSubdirectory("basalt-journey-xaml-").FullName;
        var path = Path.Combine(root, "MainWindow.axaml");
        await File.WriteAllTextAsync(path, xaml, encoding ?? new System.Text.UTF8Encoding(false));

        var host = new TestWindow();
        var vm = (MainWindowViewModel)host.Window.DataContext!;
        await vm.OpenFileAsync(path, inDesigner: true);
        await host.SettleAsync();

        return new Fixture { Host = host, Vm = vm, Path = path, Root = root };
    }

    // ------------------------------------------------------------------
    // Shared helpers.
    // ------------------------------------------------------------------

    private static T Field<T>(object instance, string name)
    {
        var field = instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(instance.GetType().FullName, name);

        return (T)field.GetValue(instance)!;
    }

    private static T Single<T>(Visual root) where T : Control =>
        Assert.Single(root.GetVisualDescendants().OfType<T>());

    /// <summary>The real preview control the renderer produced for an element with this content.</summary>
    private static Button PreviewButton(DesignSurface surface, string content) =>
        Assert.Single(surface.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, content));

    private static Point Centre(Rect rect) => new(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);

    private static Point ToWindow(Visual from, TestWindow window, Point point) =>
        from.TranslatePoint(point, window.Window) ?? point;

    private static void Click(TestWindow window, Control control)
    {
        var bounds = Raster.BoundsIn(control, window.Window);
        var at = new Point(bounds.X + bounds.Width / 2.0, bounds.Y + bounds.Height / 2.0);

        window.Window.MouseDown(at, MouseButton.Left);
        window.Window.MouseUp(at, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// Finds the realised row for an element named like <paramref name="containing"/>
    /// in the Element Tree and clicks it with a real pointer press/release on its own
    /// screen pixels, the same path a user takes.
    /// </summary>
    private static void ClickTreeRow(TestWindow window, ElementTreePanel tree, string containing)
    {
        var treeView = tree.GetVisualDescendants().OfType<TreeView>().Single();
        var items = treeView.GetVisualDescendants().OfType<TreeViewItem>().ToList();

        var row = items.LastOrDefault(item =>
            item.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => t.Text != null && t.Text.Contains(containing, StringComparison.Ordinal)));

        Assert.True(row is not null,
            $"labels={string.Join(",", tree.Labels)} itemCount={items.Count}");

        var bounds = Raster.BoundsIn(row!, window.Window);
        var spot = new Point(bounds.X + 10, bounds.Y + bounds.Height / 2.0);

        window.Window.MouseDown(spot, MouseButton.Left);
        window.Window.MouseUp(spot, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string? what = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Assert.True(condition(), "The designer did not reach the expected state in time" + (what is null ? "." : ": " + what));
    }

    // ------------------------------------------------------------------
    // 1. Double-clicking a Toolbox item adds the control to the markup and
    //    to the Element Tree, without anything already selected to receive it.
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public async Task DoubleClickingAToolboxItemAddsTheControlToTheMarkupAndTheElementTree()
    {
        using var f = await OpenAsync(EmptyXaml);

        var toolbox = Field<ToolboxPanel>(f.Host.Window, "_toolbox");
        var list = toolbox.Body.List;

        var row = Assert.Single(list.GetVisualDescendants().OfType<ListBoxItem>(),
            item => item.DataContext is ToolboxItem entry && entry.DisplayName == "Text Box");
        row.BringIntoView();
        f.Host.Window.UpdateLayout();
        var bounds = Raster.BoundsIn(row, f.Host.Window);
        var at = new Point(bounds.X + 10, bounds.Y + bounds.Height / 2.0);

        f.Host.Window.MouseDown(at, MouseButton.Left);
        f.Host.Window.MouseUp(at, MouseButton.Left);
        f.Host.Window.MouseDown(at, MouseButton.Left);
        f.Host.Window.MouseUp(at, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        await WaitUntilAsync(() => f.Document.Text.Contains("<TextBox", StringComparison.Ordinal),
            "the markup never gained a TextBox");

        var factory = Field<IdeDockFactory>(f.Host.Window, "_factory");
        factory.SetActiveDockable(factory.ElementTree);
        await f.Host.SettleAsync(20);

        var tree = Field<ElementTreePanel>(f.Host.Window, "_elementTree");
        Assert.Contains(tree.Labels, label => label.StartsWith("TextBox", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------
    // 2. Clicking an element on the surface selects it: the Properties panel
    //    shows it and the Element Tree highlights the same node.
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public async Task ClickingAnElementOnTheSurfaceSelectsItInThePropertiesAndTheTree()
    {
        using var f = await OpenAsync(ButtonXaml);

        var factory = Field<IdeDockFactory>(f.Host.Window, "_factory");
        factory.SetActiveDockable(factory.ElementTree);
        await f.Host.SettleAsync(20);

        var surface = Single<DesignSurface>(f.Host.Window);
        Click(f.Host, PreviewButton(surface, "Go"));

        var vm = f.Vm;
        var designer = vm.ActiveDesigner!;
        var button = designer.Document.Root.Descendants().First(e => e.Name.LocalName == "Button");
        Assert.Same(button, designer.Selection);

        var properties = Field<PropertyPanel>(f.Host.Window, "_properties");
        var elementLabel = Field<TextBlock>(properties, "_element");
        Assert.Equal("Button", elementLabel.Text);
        Assert.Contains(properties.Properties.Rows.OfType<Grid>(),
            row => row.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Content"));

        var tree = Field<ElementTreePanel>(f.Host.Window, "_elementTree");
        Assert.Same(button, tree.SelectedElement);
    }

    // ------------------------------------------------------------------
    // 3. Editing a property in the Properties panel updates the markup, the
    //    surface re-renders, and Undo restores it.
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public async Task EditingAPropertyUpdatesTheMarkupRerendersAndUndoRestoresIt()
    {
        using var f = await OpenAsync(ButtonXaml);

        var surface = Single<DesignSurface>(f.Host.Window);
        Click(f.Host, PreviewButton(surface, "Go"));

        var properties = Field<PropertyPanel>(f.Host.Window, "_properties");
        var editor = ContentEditor();
        var selected = surface.Session!.Selection;

        editor.Focus();
        editor.Text = "Changed";

        // Move focus without clicking the preview background, which clears the selection.
        Assert.True(surface.Focus());
        await f.Host.SettleAsync();

        Assert.Contains("Changed", f.Document.Text);
        Assert.True(f.Document.IsModified);

        surface.RefreshNow();
        await f.Host.SettleAsync();
        Assert.Contains(surface.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Changed"));

        // Real Ctrl+Z, through the window's own key binding - the same
        // gesture the Edit menu's Undo entry is bound to.
        f.Host.Window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, null);
        await f.Host.SettleAsync();

        Assert.DoesNotContain("Changed", f.Document.Text);
        Assert.Contains("Content=\"Go\"", f.Document.Text);
        Assert.Equal("Go", ContentEditor().Text);
        Assert.Same(selected, surface.Session.Selection);

        surface.RefreshNow();
        await f.Host.SettleAsync();
        Assert.Contains(surface.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Go"));

        f.Vm.RedoCommand.Execute(null);
        await f.Host.SettleAsync();
        Assert.Contains("Content=\"Changed\"", f.Document.Text);
        Assert.Equal("Changed", ContentEditor().Text);
        Assert.Same(selected, surface.Session.Selection);

        TextBox ContentEditor()
        {
            var row = Assert.Single(properties.Properties.Rows.OfType<Grid>(),
                candidate => candidate.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == "Content"));
            return Assert.Single(row.GetVisualDescendants().OfType<TextBox>());
        }
    }

    // ------------------------------------------------------------------
    // 4. Dragging moves, a corner grip resizes, and the arrow keys nudge the
    //    selected control - each written to the markup as it happens.
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public async Task DraggingResizingAndNudgingTheSelectionUpdateTheMarkup()
    {
        using var f = await OpenAsync(ButtonXaml);

        var surface = Single<DesignSurface>(f.Host.Window);
        Click(f.Host, PreviewButton(surface, "Go"));

        // Move: from the middle of the button, 30 right and 15 down.
        var boundsBefore = surface.SelectionBoundsForTests!.Value;
        var from = ToWindow(surface, f.Host, Centre(boundsBefore));
        var to = from + new Vector(30, 15);

        f.Host.Window.MouseDown(from, MouseButton.Left);
        f.Host.Window.MouseMove(from + new Vector(4, 4));
        f.Host.Window.MouseMove(to);
        f.Host.Window.MouseUp(to, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        await WaitUntilAsync(() => f.Document.Text.Contains("Canvas.Left=\"50\"", StringComparison.Ordinal),
            "the drag did not move the button");
        await WaitUntilAsync(() => f.Document.Text.Contains("Canvas.Top=\"45\"", StringComparison.Ordinal));

        // Resize: grab the bottom-right handle and pull it out by (20, 10).
        // Alt held, as in Visual Studio, so there is nothing to snap to -
        // there is only one control on the canvas, but the edges of the
        // canvas itself are still candidates.
        var boundsAfterMove = surface.SelectionBoundsForTests!.Value;
        var grip = ToWindow(surface, f.Host, boundsAfterMove.BottomRight);
        var resizeTo = grip + new Vector(20, 10);

        f.Host.Window.MouseDown(grip, MouseButton.Left, RawInputModifiers.Alt);
        f.Host.Window.MouseMove(grip + new Vector(4, 4), RawInputModifiers.Alt | RawInputModifiers.LeftMouseButton);
        f.Host.Window.MouseMove(resizeTo, RawInputModifiers.Alt | RawInputModifiers.LeftMouseButton);
        f.Host.Window.MouseUp(resizeTo, MouseButton.Left, RawInputModifiers.Alt);
        Dispatcher.UIThread.RunJobs();

        await WaitUntilAsync(() => f.Document.Text.Contains("Width=\"100\"", StringComparison.Ordinal),
            "the resize did not change the width");
        await WaitUntilAsync(() => f.Document.Text.Contains("Height=\"34\"", StringComparison.Ordinal));

        // Nudge: one key at a time, as a person presses them.
        f.Host.Window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
        await WaitUntilAsync(() => f.Document.Text.Contains("Canvas.Left=\"51\"", StringComparison.Ordinal),
            "Right did not nudge the button");
        await f.Host.SettleAsync(1);
        f.Host.Window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
        await WaitUntilAsync(() => f.Document.Text.Contains("Canvas.Top=\"46\"", StringComparison.Ordinal),
            "Down did not nudge the button");
    }

    // ------------------------------------------------------------------
    // 4b. Delete removes the selection, and Undo brings it back.
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public async Task F4MovesFocusFromTheDesignerToThePropertySearch()
    {
        using var fixture = await OpenAsync(ButtonXaml);
        var surface = Single<DesignSurface>(fixture.Host.Window);
        Click(fixture.Host, PreviewButton(surface, "Go"));
        Assert.True(surface.IsKeyboardFocusWithin);

        fixture.Host.Window.KeyPress(Key.F4, RawInputModifiers.None, PhysicalKey.F4, null);
        await WaitUntilAsync(() => fixture.Host.Window.GetVisualDescendants().OfType<PropertyPanel>()
            .Any(panel => panel.IsKeyboardFocusWithin));
        var panel = Single<PropertyPanel>(fixture.Host.Window);
        var focusedBox = Assert.Single(panel.GetVisualDescendants().OfType<TextBox>(), box => box.IsFocused);
        var searchLabel = Basalt.Core.Localization.Localizer.Get(Basalt.Core.Localization.StringKeys.PropertiesSearch);
        Assert.Equal(searchLabel, focusedBox.PlaceholderText);
        Assert.Equal(searchLabel, Avalonia.Automation.AutomationProperties.GetName(focusedBox));

        var window = fixture.Host.Window;
        window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
        Dispatcher.UIThread.RunJobs();

        var sortLabel = Localizer.Get(StringKeys.PropertiesSortByCategory);
        var sort = Assert.Single(panel.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>(),
            button => button.IsFocused);
        Assert.Equal(sortLabel, Avalonia.Automation.AutomationProperties.GetName(sort));
        Assert.True(sort.IsChecked);

        window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
        window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
        Dispatcher.UIThread.RunJobs();

        Assert.False(sort.IsChecked);
    }

    [AvaloniaFact]
    public async Task DeleteRemovesTheSelectionAndUndoRestoresIt()
    {
        using var f = await OpenAsync(ButtonXaml);

        var surface = Single<DesignSurface>(f.Host.Window);
        Click(f.Host, PreviewButton(surface, "Go"));

        f.Host.Window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, null);
        await WaitUntilAsync(() => !f.Document.Text.Contains("<Button", StringComparison.Ordinal),
            "Delete did not remove the button");

        f.Host.Window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, null);
        await WaitUntilAsync(() => f.Document.Text.Contains("<Button", StringComparison.Ordinal),
            "Undo did not bring the button back");
    }

    // ------------------------------------------------------------------
    // 5. Clicking a nested row in the Element Tree selects that element,
    //    after the branch it lives in has been expanded.
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public async Task ClickingANestedElementTreeRowSelectsItAfterExpandingTheBranch()
    {
        using var f = await OpenAsync(NestedXaml);

        var factory = Field<IdeDockFactory>(f.Host.Window, "_factory");
        factory.SetActiveDockable(factory.ElementTree);
        await f.Host.SettleAsync(20);

        var tree = Field<ElementTreePanel>(f.Host.Window, "_elementTree");

        // The branch is expanded automatically when the tree is shown, which
        // is itself the behaviour under test: the nested row has to be on
        // screen before it can be clicked, exactly as it would after a user
        // opens the StackPanel's own branch by hand. TreeView realises a
        // container's own children only once that container itself has been
        // realised and measured, so a row two levels deep needs an extra
        // layout pass beyond the root's own - polled rather than assumed,
        // the way every other wait in this file is.
        await WaitUntilAsync(
            () => tree.GetVisualDescendants().OfType<TreeView>().Single()
                .GetVisualDescendants().OfType<TreeViewItem>().Count() >= 3,
            "the StackPanel's branch never expanded down to its own child");

        Assert.Contains(tree.Labels, label => label.StartsWith("Group", StringComparison.Ordinal));
        Assert.Contains(tree.Labels, label => label.StartsWith("Inner", StringComparison.Ordinal));

        ClickTreeRow(f.Host, tree, "Inner");

        var designer = f.Vm.ActiveDesigner!;
        var inner = designer.Document.Root.Descendants().First(e => e.Name.LocalName == "Button");

        Assert.Same(inner, designer.Selection);
        Assert.Same(inner, tree.SelectedElement);

        // A branch the user closes stays closed: expanding is for rows as
        // they first appear, not something re-imposed on every layout pass.
        var group = GroupRow(tree);
        group.IsExpanded = false;
        await f.Host.SettleAsync(10);
        Assert.False(group.IsExpanded, "the collapsed branch reopened by itself");

        // Every edit rebuilds the tree's rows; the closed branch stays closed.
        designer.SetProperty("Width", "210");
        await WaitUntilAsync(() => f.Document.Text.Contains("Width=\"210\"", StringComparison.Ordinal));
        await f.Host.SettleAsync(10);
        var rebuilt = GroupRow(tree);
        Assert.False(rebuilt.IsExpanded, "an edit reopened the branch the user had closed");
    }

    // The row's own element, not its text: the Canvas row above it contains
    // "Group" among its descendants too.
    private static TreeViewItem GroupRow(ElementTreePanel tree) =>
        tree.GetVisualDescendants().OfType<TreeViewItem>().First(row =>
            row.DataContext is ElementTreePanel.Node node
            && node.Element.Attributes().Any(a => a.Name.LocalName == "Name" && a.Value == "Group"));

    /// <summary>
    /// Content written between the tags, or as a &lt;Button.Content&gt;
    /// element, is not offered as a text field: a Content attribute next to
    /// it would set the property twice and break the file.
    /// </summary>
    [AvaloniaTheory]
    [InlineData("<Button x:Name=\"Go\">Go</Button>")]
    [InlineData("<Button x:Name=\"Go\"><Button.Content><TextBlock Text=\"Go\" /></Button.Content></Button>")]
    public async Task ContentWrittenInsideTheElementIsNotOfferedAsATextField(string button)
    {
        var xaml = NestedXaml.Replace("<Button x:Name=\"Inner\" Content=\"Inner\" />", button, StringComparison.Ordinal);
        using var f = await OpenAsync(xaml);

        var tree = Field<ElementTreePanel>(f.Host.Window, "_elementTree");
        var element = f.Vm.ActiveDesigner!.Document.Root.Descendants().First(e => e.Name.LocalName == "Button");
        tree.SelectForTests(element);
        await f.Host.SettleAsync(5);

        var properties = Field<PropertyPanel>(f.Host.Window, "_properties");
        Assert.Equal("Button", Field<TextBlock>(properties, "_element").Text);
        Assert.DoesNotContain(properties.Properties.Rows.OfType<Grid>(),
            row => row.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Content"));
    }

    // ------------------------------------------------------------------
    // 6. Save, then reopen the file from disk: round trips byte for byte.
    // ------------------------------------------------------------------

    [AvaloniaTheory]
    [InlineData("net10.0")]
    [InlineData("net11.0")]
    public async Task EditingAnAvaloniaSolutionInTheDesignerBuildsTheSavedMarkup(string targetFramework)
    {
        var root = Directory.CreateTempSubdirectory("basalt-avalonia-designer-solution-").FullName;
        try
        {
            var template = targetFramework == "net11.0" ? ProjectTemplate.AvaloniaAppNet11 : ProjectTemplate.AvaloniaApp;
            if (template == ProjectTemplate.AvaloniaAppNet11)
                await SdkBuildFixture.PinAsync(root);

            var generated = await SolutionTemplates.CreateAsync(root, "DesignerProbe", template);
            var markupPath = Assert.IsType<string>(generated.MainWindowXamlPath);
            var projectBytes = await File.ReadAllBytesAsync(generated.ProjectPath);
            var solutionBytes = await File.ReadAllBytesAsync(generated.SolutionPath);
            var markup = XDocument.Parse(ButtonXaml);
            XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
            markup.Root!.SetAttributeValue(xaml + "Class", "DesignerProbe.MainWindow");
            const string originalComment = "Preserve the café label";
            markup.Root.AddFirst(new XComment(originalComment));
            var encoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
            await File.WriteAllTextAsync(markupPath, markup.ToString().ReplaceLineEndings("\r\n"), encoding);

            using var host = new TestWindow();
            var model = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            await model.OpenSolutionAsync(generated.SolutionPath);
            await model.OpenFileAsync(markupPath, inDesigner: true);
            await host.SettleAsync();
            var surface = Single<DesignSurface>(host.Window);
            Click(host, PreviewButton(surface, "Go"));
            host.Window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            await WaitUntilAsync(() => model.ActiveDocument!.Text.Contains("Canvas.Left=\"21\"", StringComparison.Ordinal));

            await model.SaveCommand.ExecuteAsync(null);
            var savedBytes = await File.ReadAllBytesAsync(markupPath);
            Assert.True(savedBytes.AsSpan().StartsWith(encoding.Preamble));
            var savedText = await File.ReadAllTextAsync(markupPath);
            Assert.Contains("\r\n", savedText, StringComparison.Ordinal);
            Assert.DoesNotContain('\n', savedText.Replace("\r\n", "", StringComparison.Ordinal));
            var saved = XDocument.Load(markupPath);
            Assert.Contains(saved.DescendantNodes().OfType<XComment>(), comment => comment.Value == originalComment);
            Assert.Equal("DesignerProbe.MainWindow", saved.Root!.Attribute(xaml + "Class")?.Value);
            Assert.Equal("21", saved.Descendants().Single(element => element.Name.LocalName == "Button")
                .Attribute("Canvas.Left")?.Value);

            UserJourneyItemsTests.InvokeMenu(host.Window,
                Localizer.Get(StringKeys.MenuBuild), Localizer.Get(StringKeys.MenuBuildBuildSolution));
            for (var attempt = 0; attempt < 300 && (model.IsBusy || model.BuildOutput.Count == 0); attempt++)
                await host.SettleAsync(1);

            var output = Path.Combine(Path.GetDirectoryName(generated.ProjectPath)!,
                "bin", "Debug", targetFramework, "DesignerProbe.dll");
            Assert.False(model.IsBusy, model.StatusMessage);
            Assert.True(File.Exists(output), string.Join(Environment.NewLine, model.BuildOutput));
            using var runtimeConfig = System.Text.Json.JsonDocument.Parse(
                await File.ReadAllTextAsync(Path.ChangeExtension(output, ".runtimeconfig.json")));
            Assert.Equal(targetFramework, runtimeConfig.RootElement.GetProperty("runtimeOptions").GetProperty("tfm").GetString());
            Assert.Equal(savedBytes, await File.ReadAllBytesAsync(markupPath));
            Assert.Equal(projectBytes, await File.ReadAllBytesAsync(generated.ProjectPath));
            Assert.Equal(solutionBytes, await File.ReadAllBytesAsync(generated.SolutionPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task OpenPreviewsKeepResourcesOfProjectsWithTheSameAssemblyName()
    {
        var root = Directory.CreateTempSubdirectory("basalt-avalonia-same-assembly-").FullName;
        try
        {
            var first = await CreateProjectAsync("First", "#1267A0", 2);
            var second = await CreateProjectAsync("Second", "#982C55", 4);
            var solutionPath = Path.Combine(root, "Both.slnx");
            new XElement("Solution",
                new XElement("Project", new XAttribute("Path", Path.GetRelativePath(root, first.Project))),
                new XElement("Project", new XAttribute("Path", Path.GetRelativePath(root, second.Project))))
                .Save(solutionPath);

            using var host = new TestWindow();
            var model = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            await model.OpenSolutionAsync(solutionPath);
            await model.OpenFileAsync(first.Markup, inDesigner: true);
            await host.SettleAsync();
            var firstSession = Assert.IsType<DesignerSession>(model.ActiveDesigner);
            await model.OpenFileAsync(second.Markup, inDesigner: true);
            await host.SettleAsync();
            var secondSession = Assert.IsType<DesignerSession>(model.ActiveDesigner);

            await model.BuildCommand.ExecuteAsync(null);
            Assert.DoesNotContain(model.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            await CheckViewAsync(second.Markup, secondSession, "#982C55", 4);
            await CheckViewAsync(first.Markup, firstSession, "#1267A0", 2);
            await CheckViewAsync(second.Markup, secondSession, "#982C55", 4);

            async Task CheckViewAsync(string markup, DesignerSession session, string expectedColor, int expectedImageWidth)
            {
                await model.OpenFileAsync(markup, inDesigner: true);
                await host.SettleAsync();
                var surface = Single<DesignSurface>(host.Window);
                Assert.Same(session, surface.Session);
                var expected = Avalonia.Media.Color.Parse(expectedColor);
                await WaitUntilAsync(() => surface.GetVisualDescendants().OfType<TextBlock>().Any(control =>
                    control.Text == "Project resource"
                    && control.Foreground is Avalonia.Media.ISolidColorBrush brush
                    && brush.Color == expected), session.Render().Error ?? expectedColor);

                var image = Assert.Single(surface.GetVisualDescendants().OfType<Image>());
                var bitmap = Assert.IsType<Avalonia.Media.Imaging.Bitmap>(image.Source);
                Assert.Equal(new PixelSize(expectedImageWidth, 2), bitmap.PixelSize);
            }

            async Task<(string Project, string Markup)> CreateProjectAsync(string folder, string color, int imageWidth)
            {
                var generated = await SolutionTemplates.CreateAsync(
                    Directory.CreateDirectory(Path.Combine(root, folder)).FullName, folder, ProjectTemplate.AvaloniaApp);
                var markup = Assert.IsType<string>(generated.MainWindowXamlPath);
                var projectDirectory = Path.GetDirectoryName(generated.ProjectPath)!;
                var project = XDocument.Load(generated.ProjectPath);
                project.Root!.Add(new XElement("PropertyGroup", new XElement("AssemblyName", "DesignerProbe")));
                project.Root.Add(new XElement("ItemGroup",
                    new XElement("AvaloniaResource", new XAttribute("Include", "Preview.png"))));
                project.Save(generated.ProjectPath);

                using (var image = new System.Drawing.Bitmap(imageWidth, 2))
                    image.Save(Path.Combine(projectDirectory, "Preview.png"), System.Drawing.Imaging.ImageFormat.Png);

                await File.WriteAllTextAsync(Path.Combine(projectDirectory, "Colors.axaml"), $"""
                    <ResourceDictionary xmlns="https://github.com/avaloniaui"
                                        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                      <SolidColorBrush x:Key="ProjectBrush" Color="{color}" />
                    </ResourceDictionary>
                    """);
                await File.WriteAllTextAsync(markup, $$"""
                    <Window xmlns="https://github.com/avaloniaui"
                            xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                            x:Class="{{folder}}.MainWindow">
                      <Window.Resources>
                        <ResourceDictionary>
                          <ResourceDictionary.MergedDictionaries>
                            <ResourceInclude Source="avares://DesignerProbe/Colors.axaml" />
                          </ResourceDictionary.MergedDictionaries>
                        </ResourceDictionary>
                      </Window.Resources>
                      <StackPanel>
                        <TextBlock Text="Project resource" Foreground="{StaticResource ProjectBrush}" />
                        <Image Source="avares://DesignerProbe/Preview.png" />
                      </StackPanel>
                    </Window>
                    """);
                return (generated.ProjectPath, markup);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaTheory]
    [InlineData(false, "net10.0")]
    [InlineData(true, "net10.0")]
    [InlineData(false, "net11.0")]
    [InlineData(true, "net11.0")]
    public async Task RebuildingAReferencedProjectRefreshesItsEmbeddedResources(bool mapLibraryToRelease, string targetFramework)
    {
        var requiresNet11 = targetFramework == "net11.0";
        Assert.SkipWhen(requiresNet11 && Environment.Version.Major < 11,
            "The .NET 11 designer host is required to load a .NET 11 project.");

        var root = Directory.CreateTempSubdirectory("basalt-avalonia-referenced-asset-").FullName;
        try
        {
            if (requiresNet11) await SdkBuildFixture.PinAsync(root);

            var template = requiresNet11 ? ProjectTemplate.AvaloniaAppNet11 : ProjectTemplate.AvaloniaApp;
            var application = await SolutionTemplates.CreateAsync(root, "DesignerProbe", template);
            var applicationDirectory = Path.GetDirectoryName(application.ProjectPath)!;
            var libraryDirectory = Directory.CreateDirectory(Path.Combine(root, "PreviewLibrary")).FullName;
            var libraryPath = Path.Combine(libraryDirectory, "PreviewLibrary.vbproj");
            var imagePath = Path.Combine(libraryDirectory, "Preview.png");
            var markupPath = Assert.IsType<string>(application.MainWindowXamlPath);
            var project = XDocument.Load(application.ProjectPath);
            var avaloniaReference = project.Descendants("PackageReference")
                .First(element => (string?)element.Attribute("Include") == "Avalonia");
            new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                new XElement("PropertyGroup", new XElement("TargetFramework", targetFramework)),
                new XElement("ItemGroup", new XElement(avaloniaReference),
                    new XElement("AvaloniaResource", new XAttribute("Include", "Preview.png"),
                        mapLibraryToRelease ? new XAttribute("Condition", "'$(Configuration)' == 'Release'") : null)))
                .Save(libraryPath);
            project.Root!.Add(new XElement("ItemGroup", new XElement("ProjectReference",
                new XAttribute("Include", Path.GetRelativePath(applicationDirectory, libraryPath)))));
            project.Save(application.ProjectPath);
            var solutionPath = application.SolutionPath;
            if (mapLibraryToRelease)
            {
                solutionPath = Path.Combine(root, "DesignerMapping.slnx");
                new XElement("Solution",
                    new XElement("Project", new XAttribute("Path", Path.GetRelativePath(root, application.ProjectPath))),
                    new XElement("Project", new XAttribute("Path", Path.GetRelativePath(root, libraryPath)),
                        new XElement("BuildType", new XAttribute("Solution", "Debug|Any CPU"),
                            new XAttribute("Project", "Release"))))
                    .Save(solutionPath);
            }

            var savedSolution = await File.ReadAllBytesAsync(solutionPath);
            await File.WriteAllTextAsync(markupPath, """
                <Window xmlns="https://github.com/avaloniaui"
                        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                        x:Class="DesignerProbe.MainWindow">
                  <Window.Resources>
                    <ResourceDictionary>
                      <ResourceDictionary.MergedDictionaries>
                        <ResourceInclude Source="avares://PreviewLibrary/Colors.axaml" />
                      </ResourceDictionary.MergedDictionaries>
                    </ResourceDictionary>
                  </Window.Resources>
                  <Window.Styles>
                    <StyleInclude Source="avares://PreviewLibrary/LibraryStyles.axaml" />
                  </Window.Styles>
                  <StackPanel>
                    <TextBlock Classes="libraryPreview" Foreground="{StaticResource LibraryBrush}" Text="Library static resource" />
                    <TextBlock Foreground="{DynamicResource LibraryBrush}" Text="Library dynamic resource" />
                    <Border Name="LibrarySwatch" Width="24" Height="24" Background="{DynamicResource LibraryBrush}" />
                    <Image Source="avares://PreviewLibrary/Preview.png" />
                  </StackPanel>
                </Window>
                """);
            var savedApplicationProject = await File.ReadAllBytesAsync(application.ProjectPath);
            var savedLibraryProject = await File.ReadAllBytesAsync(libraryPath);
            var savedMarkup = await File.ReadAllBytesAsync(markupPath);

            using var host = new TestWindow();
            var model = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            await model.OpenSolutionAsync(solutionPath);
            await model.OpenFileAsync(markupPath, inDesigner: true);
            await host.SettleAsync();
            var surface = Single<DesignSurface>(host.Window);
            var session = Assert.IsType<DesignerSession>(surface.Session);
            var renderer = Field<XamlPreviewRenderer>(session, "_renderer");
            await BuildWithResourcesAsync(2, "#1267A0");
            var firstContext = PreviewContextReference(renderer);
            await BuildWithResourcesAsync(4, "#982C55");
            var secondContext = PreviewContextReference(renderer);
            await BuildWithResourcesAsync(6, "#317943");
            var thirdContext = PreviewContextReference(renderer);
            await BuildWithResourcesAsync(8, "#664A91");
            var fourthContext = PreviewContextReference(renderer);

            foreach (var context in new[] { firstContext, secondContext, thirdContext })
                Assert.True(await IsPreviewContextCollectedAsync(context), "A replaced build context remains alive.");
            Assert.True(fourthContext.IsAlive);

            Assert.True(await model.CleanAsync(), string.Join(Environment.NewLine, model.BuildOutput));
            await host.SettleAsync();
            Assert.Null(renderer.LocalAssembly);
            Assert.Empty(surface.GetVisualDescendants().OfType<Image>());
            Assert.Same(session, model.ActiveDesigner);
            Assert.True(await IsPreviewContextCollectedAsync(fourthContext),
                "The cleaned build context remains alive while the designer is open.");

            await BuildWithResourcesAsync(10, "#266F62");
            var rebuiltContext = PreviewContextReference(renderer);

            model.CloseDocument(Assert.IsType<EditorDocumentViewModel>(model.ActiveDocument));
            await host.SettleAsync();
            Assert.Null(renderer.LocalAssembly);
            Assert.Null(model.ActiveDesigner);
            foreach (var context in new[] { firstContext, secondContext, thirdContext, fourthContext, rebuiltContext })
                Assert.True(await IsPreviewContextCollectedAsync(context), "A build context remains alive after close.");
            Assert.Equal(savedSolution, await File.ReadAllBytesAsync(solutionPath));
            Assert.Equal(savedApplicationProject, await File.ReadAllBytesAsync(application.ProjectPath));
            Assert.Equal(savedLibraryProject, await File.ReadAllBytesAsync(libraryPath));
            Assert.Equal(savedMarkup, await File.ReadAllBytesAsync(markupPath));

            async Task BuildWithResourcesAsync(int width, string color)
            {
                using (var bitmap = new System.Drawing.Bitmap(width, 2))
                    bitmap.Save(imagePath, System.Drawing.Imaging.ImageFormat.Png);

                await File.WriteAllTextAsync(Path.Combine(libraryDirectory, "Colors.axaml"), $"""
                    <ResourceDictionary xmlns="https://github.com/avaloniaui"
                                        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                      <SolidColorBrush x:Key="LibraryBrush" Color="{color}" />
                    </ResourceDictionary>
                    """);
                var fontSize = 20 + width;
                await File.WriteAllTextAsync(Path.Combine(libraryDirectory, "LibraryStyles.axaml"), $"""
                    <Styles xmlns="https://github.com/avaloniaui">
                      <Style Selector="TextBlock.libraryPreview">
                        <Setter Property="FontSize" Value="{fontSize}" />
                      </Style>
                    </Styles>
                    """);

                await model.BuildCommand.ExecuteAsync(null);
                Assert.DoesNotContain(model.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
                Assert.Same(session, surface.Session);
                try
                {
                    await WaitUntilAsync(() => surface.GetVisualDescendants().OfType<Image>().Any(image =>
                        image.Source is Avalonia.Media.Imaging.Bitmap bitmap
                        && bitmap.PixelSize == new PixelSize(width, 2)), $"Expected image width {width}");
                }
                catch (Xunit.Sdk.XunitException)
                {
                    Assert.Fail(session.Render().Error ?? $"Expected image width {width}");
                }

                var expectedColor = Avalonia.Media.Color.Parse(color);
                foreach (var label in new[] { "Library static resource", "Library dynamic resource" })
                {
                    var control = Assert.Single(surface.GetVisualDescendants().OfType<TextBlock>(),
                        text => text.Text == label);
                    Assert.Equal(expectedColor, Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(control.Foreground).Color);
                }
                var styledText = Assert.Single(surface.GetVisualDescendants().OfType<TextBlock>(),
                    text => text.Text == "Library static resource");
                Assert.Equal(fontSize, styledText.FontSize);
                var expectedPixel = System.Drawing.Color.FromArgb(expectedColor.A, expectedColor.R, expectedColor.G, expectedColor.B);
                await WaitUntilAsync(() =>
                {
                    var swatch = Assert.Single(surface.GetVisualDescendants().OfType<Border>(),
                        border => border.Name == "LibrarySwatch");
                    if (swatch.Bounds.Size != new Size(24, 24)) return false;

                    var pixel = RenderedPixel.Read(swatch, new PixelSize(24, 24), 12, 12);
                    return pixel.ToArgb() == expectedPixel.ToArgb();
                }, $"Expected the 24 × 24 swatch to render {color} after the resource build");
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference PreviewContextReference(XamlPreviewRenderer renderer)
    {
        var assembly = Assert.IsAssignableFrom<Assembly>(renderer.LocalAssembly);
        var context = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(assembly);
        Assert.True(context?.IsCollectible);
        return new WeakReference(context);
    }

    private static async Task<bool> IsPreviewContextCollectedAsync(WeakReference reference)
    {
        for (var attempt = 0; attempt < 30 && reference.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }

        return !reference.IsAlive;
    }

    [AvaloniaFact]
    public async Task AvaloniaPreviewDiscardsALoadWhoseOutputWasInvalidated()
    {
        var root = Directory.CreateTempSubdirectory("basalt-avalonia-invalidated-preview-").FullName;
        try
        {
            var generated = await SolutionTemplates.CreateAsync(root, "PreviewInvalidation", ProjectTemplate.AvaloniaApp);
            var markup = Assert.IsType<string>(generated.MainWindowXamlPath);
            await File.WriteAllTextAsync(markup, EmptyXaml);
            using var host = new TestWindow();
            var model = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            await model.OpenSolutionAsync(generated.SolutionPath);
            await model.OpenFileAsync(markup, inDesigner: true);
            await host.SettleAsync();
            var session = Assert.IsType<DesignerSession>(Single<DesignSurface>(host.Window).Session);
            var renderer = Field<XamlPreviewRenderer>(session, "_renderer");
            var registrations = Field<System.Collections.IDictionary>(model, "_avaloniaPreviews");
            var registration = registrations[session];
            Assert.NotNull(registration);
            var assembly = typeof(DesignerSession).Assembly.Location;
            var framework = Environment.Version.Major;
            var project = generated.ProjectPath;
            var allowPublish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            model.BeforeAvaloniaPreviewPublishForTests = () => allowPublish.Task;
            var loadMethod = typeof(MainWindowViewModel).GetMethod("UpdateAvaloniaPreviewAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var pending = Assert.IsAssignableFrom<Task>(loadMethod.Invoke(model, [session, registration, assembly, 1L]));
            model.ApplySuccessfulBuild(new BuildResult(true, [], assembly, TimeSpan.Zero)
            {
                ProjectOutputs = [new(project, assembly) { TargetFramework = $"net{framework}.0" }]
            }, project, project);
            model.ApplySuccessfulBuild(new BuildResult(true, [], assembly, TimeSpan.Zero)
            {
                ProjectOutputs = [new(project, assembly) { TargetFramework = $"net{framework + 1}.0" }]
            }, project, project);

            allowPublish.SetResult();
            await pending.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Null(renderer.LocalAssembly);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

#if NET11_0_OR_GREATER
    [AvaloniaFact]
    public Task AvaloniaPreviewLoadsTheLocalAssemblyOfAMultiRuntimeBuild() =>
        VerifyPreviewUsesNet10AssemblyAsync(useForeignRuntime: true);
#else
    [AvaloniaFact]
    public Task AvaloniaPreviewLoadsNet10AssemblyFromAnSdk11Build() =>
        VerifyPreviewUsesNet10AssemblyAsync(useForeignRuntime: false);
#endif

    private static async Task VerifyPreviewUsesNet10AssemblyAsync(bool useForeignRuntime)
    {
        var root = Directory.CreateTempSubdirectory("basalt-avalonia-runtime-preview-").FullName;
        try
        {
            var generated = await SolutionTemplates.CreateAsync(root, "RuntimePreview", ProjectTemplate.AvaloniaApp);
            var markup = Assert.IsType<string>(generated.MainWindowXamlPath);
            var projectDirectory = Path.GetDirectoryName(generated.ProjectPath)!;
            var hostRuntime = System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier;
            var net11Runtime = useForeignRuntime
                ? (OperatingSystem.IsWindows() ? "linux-x64" : "win-x64")
                : hostRuntime;
            await SdkBuildFixture.PinAsync(root);
            var projectSource = await File.ReadAllTextAsync(generated.ProjectPath);
            await File.WriteAllTextAsync(generated.ProjectPath, projectSource.Replace("<TargetFramework>net10.0</TargetFramework>", $"""
                <TargetFrameworks>net10.0;net11.0</TargetFrameworks>
                <BuildInParallel>false</BuildInParallel>
                <RuntimeIdentifier Condition="'$(TargetFramework)' == 'net10.0'">{hostRuntime}</RuntimeIdentifier>
                <RuntimeIdentifier Condition="'$(TargetFramework)' == 'net11.0'">{net11Runtime}</RuntimeIdentifier>
                <SelfContained>false</SelfContained>
                <UseAppHost>false</UseAppHost>
                """, StringComparison.Ordinal));
            await File.WriteAllTextAsync(Path.Combine(projectDirectory, "RuntimeTile.vb"), """
                Namespace RuntimePreview
                    Public Class RuntimeTile
                        Inherits Avalonia.Controls.Border

                        Public Sub New()
                            Width = 48
                            Height = 48
                            Background = Avalonia.Media.Brushes.SeaGreen
                        End Sub
                    End Class
                End Namespace
                """);
            await File.WriteAllTextAsync(markup, """
                <Window xmlns="https://github.com/avaloniaui"
                        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                        xmlns:local="using:RuntimePreview"
                        x:Class="RuntimePreview.MainWindow">
                  <local:RuntimeTile />
                </Window>
                """);
            var originalProject = await File.ReadAllBytesAsync(generated.ProjectPath);
            var originalSolution = await File.ReadAllBytesAsync(generated.SolutionPath);

            using var host = new TestWindow();
            var model = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            await model.OpenSolutionAsync(generated.SolutionPath);
            await model.OpenFileAsync(markup, inDesigner: true);
            await host.SettleAsync();
            var surface = Single<DesignSurface>(host.Window);
            var session = Assert.IsType<DesignerSession>(surface.Session);
            Assert.False(session.Render().Succeeded);

            await model.BuildCommand.ExecuteAsync(null);

            var localAssembly = Path.Combine(projectDirectory, "bin", "Debug", "net10.0", hostRuntime, "RuntimePreview.dll");
            var net11Assembly = Path.Combine(projectDirectory, "bin", "Debug", "net11.0", net11Runtime, "RuntimePreview.dll");
            Assert.True(File.Exists(localAssembly), string.Join(Environment.NewLine, model.BuildOutput));
            Assert.True(File.Exists(net11Assembly), string.Join(Environment.NewLine, model.BuildOutput));
            Assert.Equal(originalProject, await File.ReadAllBytesAsync(generated.ProjectPath));
            Assert.Equal(originalSolution, await File.ReadAllBytesAsync(generated.SolutionPath));
            try
            {
                await WaitUntilAsync(() => surface.GetVisualDescendants().Any(control =>
                    control.GetType().Name == "RuntimeTile" && control.Bounds.Width >= 48 && control.Bounds.Height >= 48));
            }
            catch (Xunit.Sdk.XunitException)
            {
                Assert.Fail($"{session.Render().Error}{Environment.NewLine}{string.Join(Environment.NewLine, model.BuildOutput)}");
            }
            var tile = Assert.IsAssignableFrom<Border>(Assert.Single(surface.GetVisualDescendants(),
                control => control.GetType().Name == "RuntimeTile"));

            using var assemblyStream = File.OpenRead(localAssembly);
            using var image = new PEReader(assemblyStream);
            var metadata = image.GetMetadataReader();
            Assert.Equal(metadata.GetGuid(metadata.GetModuleDefinition().Mvid), tile.GetType().Module.ModuleVersionId);
            var pixel = RenderedPixel.Read(tile, new PixelSize(48, 48), 24, 24);
            Assert.Equal(System.Drawing.Color.SeaGreen.ToArgb(), pixel.ToArgb());

            var invalidOutput = Path.Combine(projectDirectory, "InvalidPreview.dll");
            await File.WriteAllTextAsync(invalidOutput, "This file is not a managed assembly.");
            model.ApplySuccessfulBuild(new BuildResult(true, [], invalidOutput, TimeSpan.Zero)
            {
                ProjectOutputs = [new(generated.ProjectPath, invalidOutput) { TargetFramework = "net10.0" }]
            }, generated.ProjectPath, generated.ProjectPath);

            await WaitUntilAsync(() => model.BuildOutput.Any(line =>
                line.Contains(invalidOutput, StringComparison.Ordinal)),
                "Expected Output to identify the invalid Avalonia build artifact");
            Assert.Same(tile, Assert.Single(surface.GetVisualDescendants(),
                control => control.GetType().Name == "RuntimeTile"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaTheory]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(true, true, false, true)]
    public async Task CreatingOrReplacingALinkedDictionaryRefreshesItsOpenPreview(
        bool directoryExistsOnOpen, bool dictionaryExistsOnOpen, bool replaceDirectory, bool repointProject)
    {
        var root = Directory.CreateTempSubdirectory("basalt-linked-preview-").FullName;
        try
        {
            var generated = await SolutionTemplates.CreateAsync(root, "LinkedPreview", ProjectTemplate.AvaloniaApp);
            var projectDirectory = Path.GetDirectoryName(generated.ProjectPath)!;
            var markup = Assert.IsType<string>(generated.MainWindowXamlPath);
            var sharedDirectory = Path.Combine(root, "Shared");
            if (directoryExistsOnOpen) Directory.CreateDirectory(sharedDirectory);
            var palette = Path.Combine(sharedDirectory, "Palette.axaml");
            var project = XDocument.Load(generated.ProjectPath);
            project.Root!.Add(new XElement("ItemGroup",
                new XElement("AvaloniaResource", new XAttribute("Include", Path.GetRelativePath(projectDirectory, palette)),
                    new XAttribute("Link", "Assets/Palette.axaml"))));
            project.Save(generated.ProjectPath);

            const string dictionary = """
                <ResourceDictionary xmlns="https://github.com/avaloniaui"
                                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                  <SolidColorBrush x:Key="PreviewBrush" Color="#1267A0" />
                </ResourceDictionary>
                """;
            if (dictionaryExistsOnOpen)
                await File.WriteAllTextAsync(palette, dictionary);
            await File.WriteAllTextAsync(markup, """
                <Window xmlns="https://github.com/avaloniaui">
                  <Window.Resources>
                    <ResourceDictionary>
                      <ResourceDictionary.MergedDictionaries>
                        <ResourceInclude Source="Assets/Palette.axaml" />
                      </ResourceDictionary.MergedDictionaries>
                    </ResourceDictionary>
                  </Window.Resources>
                  <Border Background="{StaticResource PreviewBrush}" Width="48" Height="48" />
                </Window>
                """);

            using var host = new TestWindow();
            var model = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            await model.OpenSolutionAsync(generated.SolutionPath);
            await model.OpenFileAsync(markup, inDesigner: true);
            await host.SettleAsync();
            var surface = Single<DesignSurface>(host.Window);
            var session = Assert.IsType<DesignerSession>(surface.Session);
            if (dictionaryExistsOnOpen)
                await WaitUntilAsync(() => Paints("#1267A0"), "The linked dictionary did not supply the initial preview color.");
            else
                Assert.False(session.Render().Succeeded);

            var updated = dictionary.Replace("#1267A0", "#982C55", StringComparison.Ordinal);
            if (repointProject)
            {
                var newDirectory = Directory.CreateDirectory(Path.Combine(root, "Replacement")).FullName;
                palette = Path.Combine(newDirectory, "Palette.axaml");
                await File.WriteAllTextAsync(palette, updated);
                var resource = Assert.Single(project.Descendants("AvaloniaResource"),
                    item => (string?)item.Attribute("Link") == "Assets/Palette.axaml");
                resource.SetAttributeValue("Include", Path.GetRelativePath(projectDirectory, palette));
                project.Save(generated.ProjectPath);
            }
            else if (directoryExistsOnOpen && !replaceDirectory)
            {
                var replacement = palette + ".external";
                await File.WriteAllTextAsync(replacement, updated);
                File.Move(replacement, palette, overwrite: true);
            }
            else
            {
                var stagedDirectory = Directory.CreateDirectory(Path.Combine(root, "Staged")).FullName;
                await File.WriteAllTextAsync(Path.Combine(stagedDirectory, "Palette.axaml"), updated);
                if (replaceDirectory)
                    Directory.Move(sharedDirectory, Path.Combine(root, "OldShared"));
                Directory.Move(stagedDirectory, sharedDirectory);
            }

            await WaitUntilAsync(() => Paints("#982C55"), "The linked dictionary replacement did not refresh the preview.");
            if (replaceDirectory || repointProject)
            {
                await File.WriteAllTextAsync(palette, dictionary);
                await WaitUntilAsync(() => Paints("#1267A0"), "The designer stopped watching the replacement directory.");
            }
            Assert.Same(session, surface.Session);
            Assert.Null(model.LastBuildStartInfo);

            bool Paints(string expectedColor)
            {
                var color = Avalonia.Media.Color.Parse(expectedColor);
                var swatch = surface.GetVisualDescendants().OfType<Border>().FirstOrDefault(candidate =>
                    candidate.Bounds.Width == 48 && candidate.Bounds.Height == 48
                    && candidate.Background is Avalonia.Media.ISolidColorBrush brush && brush.Color == color);
                if (swatch is null) return false;

                var pixel = RenderedPixel.Read(swatch, new PixelSize(48, 48), 24, 24);
                return pixel.ToArgb() == System.Drawing.Color.FromArgb(color.A, color.R, color.G, color.B).ToArgb();
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaTheory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task BuildingTheProjectRefreshesItsOpenCustomControlPreview(
        bool includeDictionary, bool absoluteIncludes, bool hasUnlistedProject)
    {
        var root = Directory.CreateTempSubdirectory("basalt-avalonia-custom-preview-").FullName;
        try
        {
            var generated = await SolutionTemplates.CreateAsync(root, "DesignerProbe", ProjectTemplate.AvaloniaApp);
            var projectDirectory = Path.GetDirectoryName(generated.ProjectPath)!;
            var markupPath = Assert.IsType<string>(generated.MainWindowXamlPath);
            if (hasUnlistedProject)
            {
                var views = Directory.CreateDirectory(Path.Combine(projectDirectory, "Views")).FullName;
                var relocatedMarkup = Path.Combine(views, Path.GetFileName(markupPath));
                File.Move(markupPath, relocatedMarkup);
                markupPath = relocatedMarkup;

                var unlistedPath = Path.Combine(views, "Unlisted.vbproj");
                await File.WriteAllTextAsync(unlistedPath, """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                    </Project>
                    """);
                Assert.Equal(unlistedPath, ExplorerFileOperations.ProjectContaining(markupPath));
            }

            var sourcePath = Path.Combine(projectDirectory, "ProjectLabel.vb");
            var imagePath = Path.Combine(projectDirectory, "Preview.png");
            var project = XDocument.Load(generated.ProjectPath);
            project.Root!.Add(new XElement("ItemGroup",
                new XElement("AvaloniaResource", new XAttribute("Include", "Preview.png"))));
            project.Save(generated.ProjectPath);
            var applicationPath = Path.Combine(projectDirectory, "App.axaml");
            var application = XDocument.Load(applicationPath);
            var avalonia = application.Root!.Name.Namespace;
            application.Root.SetAttributeValue("RequestedThemeVariant", "Dark");
            var applicationResources = new XElement(avalonia + "Application.Resources");
            application.Root.AddFirst(applicationResources);
            var resourcesPath = Path.Combine(projectDirectory, "PreviewResources.axaml");
            var stylesPath = Path.Combine(projectDirectory, "PreviewStyles.axaml");
            const string resourceMarkup = """
                <ResourceDictionary xmlns="https://github.com/avaloniaui"
                                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                  <SolidColorBrush x:Key="PreviewBrush" Color="#1267A0" />
                </ResourceDictionary>
                """;
            if (includeDictionary)
            {
                var source = absoluteIncludes
                    ? "avares://DesignerProbe/PreviewResources.axaml"
                    : "PreviewResources.axaml";
                applicationResources.Add(new XElement(avalonia + "ResourceDictionary",
                    new XElement(avalonia + "ResourceDictionary.MergedDictionaries",
                        new XElement(avalonia + "ResourceInclude", new XAttribute("Source", source)))));
                await File.WriteAllTextAsync(resourcesPath, resourceMarkup);
            }
            else
            {
                applicationResources.Add(new XElement(avalonia + "SolidColorBrush",
                    new XAttribute(XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml"), "PreviewBrush"),
                    new XAttribute("Color", "#1267A0")));
            }
            var applicationStyles = application.Root.Element(avalonia + "Application.Styles")!;
            var previewStyle = new XElement(avalonia + "Style", new XAttribute("Selector", ":is(TextBlock).projectPreview"),
                new XElement(avalonia + "Setter", new XAttribute("Property", "FontSize"),
                    new XAttribute("Value", "27")));
            if (absoluteIncludes)
            {
                applicationStyles.Add(new XElement(avalonia + "StyleInclude",
                    new XAttribute("Source", "avares://DesignerProbe/PreviewStyles.axaml")));
                new XElement(avalonia + "Styles", previewStyle).Save(stylesPath);
            }
            else
            {
                applicationStyles.Add(previewStyle);
            }
            application.Save(applicationPath);
            using (var firstImage = new System.Drawing.Bitmap(2, 2))
                firstImage.Save(imagePath, System.Drawing.Imaging.ImageFormat.Png);

            const string labelSource = """
                Namespace DesignerProbe
                    Public Class ProjectLabel
                        Inherits Avalonia.Controls.TextBlock

                        Public Sub New()
                            Text = "From the project assembly"
                        End Sub
                    End Class
                End Namespace
                """;
            await File.WriteAllTextAsync(sourcePath, labelSource);
            await File.WriteAllTextAsync(markupPath, """
                <Window xmlns="https://github.com/avaloniaui"
                        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                        xmlns:local="using:DesignerProbe"
                        x:Class="DesignerProbe.MainWindow">
                  <Window.Styles>
                    <Style Selector="TextBlock.localPreview">
                      <Setter Property="FontSize" Value="31" />
                    </Style>
                  </Window.Styles>
                  <StackPanel>
                    <local:ProjectLabel Classes="projectPreview" Foreground="{StaticResource PreviewBrush}"
                                        Background="{DynamicResource PreviewBrush}" />
                    <TextBlock Classes="projectPreview localPreview" Text="Local style" />
                    <Image Source="Preview.png" />
                  </StackPanel>
                </Window>
                """);
            var viewResourcesPath = Path.Combine(projectDirectory, "ViewResources.axaml");
            if (includeDictionary)
            {
                var viewMarkup = XDocument.Load(markupPath);
                if (hasUnlistedProject)
                    viewMarkup.Descendants(avalonia + "Image").Single().SetAttributeValue("Source", "/Preview.png");
                var viewResourceSource = absoluteIncludes ? "/ViewResources.axaml" : "ViewResources.axaml";
                viewMarkup.Root!.AddFirst(new XElement(avalonia + "Window.Resources",
                    new XElement(avalonia + "ResourceDictionary",
                        new XElement(avalonia + "ResourceDictionary.MergedDictionaries",
                            new XElement(avalonia + "ResourceInclude", new XAttribute("Source", viewResourceSource))))));
                viewMarkup.Descendants(avalonia + "TextBlock").Single().SetAttributeValue("Background",
                    "{StaticResource ViewBrush}");
                viewMarkup.Save(markupPath);
                await File.WriteAllTextAsync(viewResourcesPath,
                    resourceMarkup.Replace("PreviewBrush", "ViewBrush", StringComparison.Ordinal));
            }

            using var host = new TestWindow();
            var model = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            await model.OpenSolutionAsync(generated.SolutionPath);
            await model.OpenFileAsync(markupPath, inDesigner: true);
            await host.SettleAsync();
            var surface = Single<DesignSurface>(host.Window);
            host.Window.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;
            var session = Assert.IsType<DesignerSession>(surface.Session);
            Assert.False(session.Render().Succeeded);

            await model.BuildCommand.ExecuteAsync(null);
            Assert.DoesNotContain(model.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            string? previewError = null;
            try
            {
                await WaitUntilAsync(() => surface.GetVisualDescendants().OfType<TextBlock>()
                    .Any(control => control.Text == "From the project assembly"));
            }
            catch (Xunit.Sdk.XunitException)
            {
                previewError = session.Render().Error ?? string.Join(Environment.NewLine, model.BuildOutput);
            }

            Assert.True(previewError is null, previewError);
            var firstControl = Assert.Single(surface.GetVisualDescendants().OfType<TextBlock>(),
                control => control.Text == "From the project assembly");
            var originalModuleId = firstControl.GetType().Module.ModuleVersionId;
            Assert.Equal(27, firstControl.FontSize);
            Assert.Equal(Avalonia.Styling.ThemeVariant.Dark, firstControl.ActualThemeVariant);
            Assert.Equal(31, Assert.Single(surface.GetVisualDescendants().OfType<TextBlock>(),
                control => control.Text == "Local style").FontSize);
            Assert.Equal(Avalonia.Media.Color.Parse("#1267A0"),
                Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(firstControl.Foreground).Color);
            Assert.Equal(Avalonia.Media.Color.Parse("#1267A0"),
                Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(firstControl.Background).Color);
            var firstPreviewImage = Assert.Single(surface.GetVisualDescendants().OfType<Image>());
            Assert.Equal(new PixelSize(2, 2), Assert.IsType<Avalonia.Media.Imaging.Bitmap>(firstPreviewImage.Source).PixelSize);

            if (includeDictionary)
            {
                await model.OpenFileAsync(resourcesPath);
                var resourceDocument = model.OpenDocuments.Single(document => document.FilePath == resourcesPath);
                resourceDocument.Text = resourceMarkup.Replace("#1267A0", "#982C55", StringComparison.Ordinal);
                await model.OpenFileAsync(markupPath, inDesigner: true);
                await host.SettleAsync();
                surface = Single<DesignSurface>(host.Window);
                Assert.Same(session, surface.Session);
                await resourceDocument.SaveAsync();
                await WaitUntilAsync(() => surface.GetVisualDescendants().OfType<TextBlock>()
                    .Any(control => control.Text == "From the project assembly"
                        && control.Foreground is Avalonia.Media.ISolidColorBrush brush
                        && brush.Color == Avalonia.Media.Color.Parse("#982C55")),
                    "The open preview did not pick up the saved application resource.");

                var replacement = resourcesPath + ".external";
                await File.WriteAllTextAsync(replacement, resourceMarkup.Replace("#1267A0", "#6F4A8E", StringComparison.Ordinal));
                File.Move(replacement, resourcesPath, overwrite: true);
                await WaitUntilAsync(() => surface.GetVisualDescendants().OfType<TextBlock>()
                    .Any(control => control.Text == "From the project assembly"
                        && control.Foreground is Avalonia.Media.ISolidColorBrush brush
                        && brush.Color == Avalonia.Media.Color.Parse("#6F4A8E")),
                    "The open preview did not pick up the external replacement of the application resource.");
            }

            await File.WriteAllTextAsync(sourcePath, labelSource.Replace(
                "From the project assembly", "From the rebuilt project assembly", StringComparison.Ordinal));
            if (includeDictionary)
            {
                await File.WriteAllTextAsync(resourcesPath, resourceMarkup.Replace("#1267A0", "#982C55", StringComparison.Ordinal));
                await File.WriteAllTextAsync(viewResourcesPath, resourceMarkup
                    .Replace("PreviewBrush", "ViewBrush", StringComparison.Ordinal)
                    .Replace("#1267A0", "#317943", StringComparison.Ordinal));
            }
            if (absoluteIncludes)
            {
                var styles = XDocument.Load(stylesPath);
                styles.Descendants(avalonia + "Setter").Single().SetAttributeValue("Value", "29");
                styles.Save(stylesPath);
            }
            using (var updatedImage = new System.Drawing.Bitmap(4, 3))
                updatedImage.Save(imagePath, System.Drawing.Imaging.ImageFormat.Png);

            Guid? loadedModuleId = null;
            session.PreviewContextChanged += (_, _) =>
                loadedModuleId = Field<XamlPreviewRenderer>(session, "_renderer")
                    .LocalAssembly?.ManifestModule.ModuleVersionId;
            await model.BuildCommand.ExecuteAsync(null);
            Assert.DoesNotContain(model.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            var compiledAssembly = Path.Combine(projectDirectory, "bin", "Debug", "net10.0", "DesignerProbe.dll");
            using (var output = File.OpenRead(compiledAssembly))
            using (var image = new PEReader(output))
            {
                var metadata = image.GetMetadataReader();
                Assert.NotEqual(originalModuleId, metadata.GetGuid(metadata.GetModuleDefinition().Mvid));
            }
            try
            {
                await WaitUntilAsync(() => surface.GetVisualDescendants().OfType<TextBlock>()
                    .Any(control => control.Text == "From the rebuilt project assembly"));
            }
            catch (Xunit.Sdk.XunitException)
            {
                var rendered = session.Render();
                var visibleText = string.Join(", ", surface.GetVisualDescendants().OfType<TextBlock>()
                    .Select(control => control.Text));
                var renderedText = (rendered.Root as StackPanel)?.Children.OfType<TextBlock>().FirstOrDefault()?.Text;
                Assert.Fail($"Preview: {rendered.Error ?? renderedText}\nSurface: {visibleText}\n"
                    + $"First module: {originalModuleId}; loaded module: {loadedModuleId}\n"
                    + string.Join(Environment.NewLine, model.BuildOutput));
            }

            Assert.Same(session, surface.Session);
            var rebuiltControl = Assert.Single(surface.GetVisualDescendants().OfType<TextBlock>(),
                control => control.Text == "From the rebuilt project assembly");
            Assert.NotEqual(originalModuleId, rebuiltControl.GetType().Module.ModuleVersionId);
            Assert.Equal(absoluteIncludes ? 29 : 27, rebuiltControl.FontSize);
            if (includeDictionary)
            {
                var viewControl = Assert.Single(surface.GetVisualDescendants().OfType<TextBlock>(),
                    control => control.Text == "Local style");
                Assert.Equal(Avalonia.Media.Color.Parse("#317943"),
                    Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(viewControl.Background).Color);
            }
            var rebuiltBrush = Avalonia.Media.Color.Parse(includeDictionary ? "#982C55" : "#1267A0");
            Assert.Equal(rebuiltBrush,
                Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(rebuiltControl.Foreground).Color);
            Assert.Equal(rebuiltBrush,
                Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(rebuiltControl.Background).Color);
            var rebuiltPreviewImage = Assert.Single(surface.GetVisualDescendants().OfType<Image>());
            Assert.Equal(new PixelSize(4, 3), Assert.IsType<Avalonia.Media.Imaging.Bitmap>(rebuiltPreviewImage.Source).PixelSize);
            Assert.False(model.ActiveDocument!.IsModified);

            await File.WriteAllTextAsync(sourcePath, labelSource.Replace(
                "Text = \"From the project assembly\"", "Text = UndefinedPreviewValue", StringComparison.Ordinal));
            await model.BuildCommand.ExecuteAsync(null);
            Assert.Contains(model.Diagnostics, diagnostic => diagnostic.Id == "BC30451"
                && diagnostic.Severity == DiagnosticSeverity.Error);
            Assert.Same(session, surface.Session);
            Assert.Contains(rebuiltControl, surface.GetVisualDescendants());
            Assert.Contains(rebuiltPreviewImage, surface.GetVisualDescendants());
            Assert.False(model.ActiveDocument!.IsModified);

            var unreadableAssembly = Path.Combine(root, "unreadable.dll");
            await File.WriteAllTextAsync(unreadableAssembly, "An incomplete build output.");
            model.RaiseProjectBuiltForTests(generated.ProjectPath, unreadableAssembly, long.MaxValue);
            var errorPrefix = Localizer.Get(StringKeys.AvaloniaDesignerAssemblyLoadFailed,
                Path.GetFileName(generated.ProjectPath), unreadableAssembly, "").TrimEnd();
            await WaitUntilAsync(() => model.BuildOutput.Any(line => line.StartsWith(errorPrefix, StringComparison.Ordinal)),
                "The designer did not report the unreadable assembly.");
            Assert.Contains(rebuiltControl, surface.GetVisualDescendants());
            Assert.Contains(rebuiltPreviewImage, surface.GetVisualDescendants());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SavingXamlUpdatesOnlyTheCleanCompanionTab(bool companionIsDirty, bool designerVisibleDuringSave)
    {
        using var fixture = await OpenAsync(ButtonXaml);
        var designer = fixture.Document;
        await fixture.Vm.OpenFileAsync(fixture.Path, inDesigner: false);
        var source = Assert.IsType<EditorDocumentViewModel>(fixture.Vm.ActiveDocument);
        Assert.NotSame(designer, source);
        source.Text = source.Text.Replace("Content=\"Go\"", "Content=\"Saved from source\"", StringComparison.Ordinal);

        if (companionIsDirty)
            designer.Text = designer.Text.Replace("Content=\"Go\"", "Content=\"Unsaved designer edit\"", StringComparison.Ordinal);

        var previousDesignerText = designer.Text;
        if (designerVisibleDuringSave)
        {
            await fixture.Vm.OpenFileAsync(fixture.Path, inDesigner: true);
            await fixture.Host.SettleAsync();
            Assert.Same(designer, fixture.Vm.ActiveDocument);
            await fixture.Vm.SaveDocumentWithStatusAsync(source);
        }
        else
        {
            await fixture.Vm.SaveCommand.ExecuteAsync(null);
        }

        Assert.Equal(source.Text, await File.ReadAllTextAsync(fixture.Path));
        Assert.False(source.IsModified);
        Assert.Equal(companionIsDirty ? previousDesignerText : source.Text, designer.Text);
        Assert.Equal(companionIsDirty, designer.IsModified);

        var designerTab = Assert.Single(fixture.Host.Window.GetVisualDescendants()
            .OfType<Dock.Avalonia.Controls.DocumentTabStripItem>(), tab =>
                tab.DataContext is Basalt.Shell.Docking.IdeDocument docked && ReferenceEquals(docked.Document, designer));
        if (!designerVisibleDuringSave)
            Click(fixture.Host, designerTab);
        await fixture.Host.SettleAsync();
        Assert.Same(designer, fixture.Vm.ActiveDocument);
        var expectedContent = companionIsDirty ? "Unsaved designer edit" : "Saved from source";
        await WaitUntilAsync(() => Single<DesignSurface>(fixture.Host.Window).GetVisualDescendants().OfType<Button>()
            .Any(button => Equals(button.Content, expectedContent)), "The reopened designer still shows stale markup.");
        var surface = Single<DesignSurface>(fixture.Host.Window);
        var session = Assert.IsType<DesignerSession>(fixture.Vm.ActiveDesigner);
        Assert.Same(session, surface.Session);
        var button = Assert.Single(session.Document.Root.Descendants(), element => element.Name.LocalName == "Button");
        Assert.Equal(expectedContent, button.Attribute("Content")?.Value);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(true, "utf-16")]
    [InlineData(true, "utf-16be")]
    [InlineData(true, "utf-32")]
    [InlineData(true, "utf-32be")]
    public async Task SavingTheDesignerPreservesExternalFileChanges(bool removeFile, string? declaredEncoding = null)
    {
        var encoding = declaredEncoding is null ? null : System.Text.Encoding.GetEncoding(declaredEncoding);
        var markup = declaredEncoding is null ? ButtonXaml : $"<?xml version=\"1.0\" encoding=\"{declaredEncoding}\"?>\n{ButtonXaml}";
        using var fixture = await OpenAsync(markup, encoding);
        var surface = Single<DesignSurface>(fixture.Host.Window);
        Click(fixture.Host, PreviewButton(surface, "Go"));
        fixture.Host.Window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
        await WaitUntilAsync(() => fixture.Document.Text.Contains("Canvas.Left=\"21\"", StringComparison.Ordinal));

        var externalText = ButtonXaml.Replace(">Go<", ">External<", StringComparison.Ordinal) + "\n<!-- external -->";
        if (removeFile)
            File.Delete(fixture.Path);
        else
            await File.WriteAllTextAsync(fixture.Path, externalText);

        await fixture.Vm.SaveCommand.ExecuteAsync(null);

        Assert.Contains(fixture.Path, fixture.Vm.StatusMessage);
        Assert.True(fixture.Document.IsModified);
        Assert.Contains("Canvas.Left=\"21\"", fixture.Document.Text);
        Assert.Equal(removeFile ? null : externalText,
            File.Exists(fixture.Path) ? await File.ReadAllTextAsync(fixture.Path) : null);

        var copyPath = Path.Combine(Path.GetDirectoryName(fixture.Path)!, "Recovered.axaml");
        var unsavedMarkup = fixture.Document.Text;
        fixture.Host.Window.PickDocumentCopyPathForTests = document =>
        {
            Assert.Same(fixture.Document, document);
            return Task.FromResult<string?>(copyPath);
        };
        UserJourneyItemsTests.InvokeMenu(fixture.Host.Window,
            Localizer.Get(StringKeys.MenuFile), Localizer.Get(StringKeys.MenuFileSaveCopy));
        await WaitUntilAsync(() => File.Exists(copyPath), "The designer recovery copy was not created.");

        Assert.Equal(unsavedMarkup, await File.ReadAllTextAsync(copyPath));
        if (declaredEncoding is not null)
        {
            var copy = XDocument.Load(copyPath);
            Assert.Equal(declaredEncoding, copy.Declaration?.Encoding);
            var copyBytes = await File.ReadAllBytesAsync(copyPath);
            Assert.True(copyBytes.AsSpan().StartsWith(encoding!.Preamble));
        }
        Assert.Equal(removeFile ? null : externalText,
            File.Exists(fixture.Path) ? await File.ReadAllTextAsync(fixture.Path) : null);
        Assert.Same(fixture.Document, fixture.Vm.ActiveDocument);
        Assert.True(fixture.Document.IsModified);
    }

    [AvaloniaTheory]
    [InlineData("\n", false)]
    [InlineData("\r\n", true)]
    public async Task SavingAndReopeningTheDesignerFileRoundTrips(string lineEnding, bool changeEncoding)
    {
        var markup = "<!-- View license -->\n" + ButtonXaml + "\n<!-- End of view -->";
        markup = markup.ReplaceLineEndings(lineEnding);
        using var f = await OpenAsync(markup);

        var surface = Single<DesignSurface>(f.Host.Window);
        Click(f.Host, PreviewButton(surface, "Go"));

        f.Host.Window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
        await WaitUntilAsync(() => f.Document.Text.Contains("Canvas.Left=\"21\"", StringComparison.Ordinal));

        if (changeEncoding)
            await File.WriteAllTextAsync(f.Path, markup, System.Text.Encoding.Unicode);

        await f.Vm.SaveCommand.ExecuteAsync(null);
        var savedBytes = await File.ReadAllBytesAsync(f.Path);
        Assert.Equal(changeEncoding, savedBytes.AsSpan().StartsWith(System.Text.Encoding.Unicode.Preamble));
        var saved = await File.ReadAllTextAsync(f.Path);
        Assert.Contains("Canvas.Left=\"21\"", saved);
        Assert.Equal(saved.ReplaceLineEndings(lineEnding), saved);
        Assert.StartsWith("<!-- View license -->" + lineEnding, saved);
        Assert.EndsWith("<!-- End of view -->" + lineEnding, saved);

        f.Vm.CloseActiveDocument();
        await f.Host.SettleAsync(3);
        await f.Vm.OpenFileAsync(f.Path, inDesigner: true);
        await f.Host.SettleAsync(5);

        var reopenedSurface = Single<DesignSurface>(f.Host.Window);
        Assert.Contains(reopenedSurface.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Go"));
        Assert.Equal(saved, f.Document.Text);
        Assert.Equal("21", f.Vm.ActiveDesigner!.Document.Root.Descendants()
            .First(e => e.Name.LocalName == "Button").Attribute("Canvas.Left")?.Value);
    }

    // ------------------------------------------------------------------
    // 6b. Editing the markup by hand in the text view and switching back to
    //     the designer shows the change: no stale session left over.
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public async Task CorrectingInvalidMarkupRestoresTheDesignerSelection()
    {
        using var f = await OpenAsync(ButtonXaml);
        var originalSession = f.Vm.ActiveDesigner!;
        originalSession.Select(originalSession.Document.Root.Descendants().Single(e => e.Name.LocalName == "Button"));
        var host = Single<DesignerHost>(f.Host.Window);

        host.ShowText();
        f.Document.Text = ButtonXaml.Replace("</Canvas>", "", StringComparison.Ordinal);
        host.ShowDesigner();
        await f.Host.SettleAsync();
        Assert.Null(f.Vm.DesignerSessionFor(f.Document));
        Assert.True(f.Vm.DesignerProblems.ContainsKey(f.Document));

        host.ShowText();
        f.Document.Text = ButtonXaml.Replace("Content=\"Go\"", "Content=\"Repaired\"", StringComparison.Ordinal);
        host.ShowDesigner();
        await f.Host.SettleAsync();

        var designer = f.Vm.DesignerSessionFor(f.Document)!;
        var button = designer.Document.Root.Descendants().Single(e => e.Name.LocalName == "Button");
        Assert.Same(button, designer.Selection);
        Assert.False(f.Vm.DesignerProblems.ContainsKey(f.Document));
        Assert.Contains(Single<DesignSurface>(f.Host.Window).GetVisualDescendants().OfType<Button>(),
            control => Equals(control.Content, "Repaired"));
    }

    [AvaloniaFact]
    public async Task EditingTheMarkupInTheCodeViewAndSwitchingBackShowsTheChange()
    {
        using var f = await OpenAsync(ButtonXaml);

        var originalSession = f.Vm.ActiveDesigner!;
        var originalButton = originalSession.Document.Root.Descendants().Single(e => e.Name.LocalName == "Button");
        originalSession.Select(originalButton);

        var host = Single<DesignerHost>(f.Host.Window);
        host.ShowText();
        await f.Host.SettleAsync();

        // What the text half of the tab does on every keystroke (see
        // XamlElementTreeSelectionTests.SavingAfterEditingTheTextByHandKeepsWhatWasTyped
        // for the same convention): this is not testing the text editor's own
        // typing, only that the designer picks the result up again.
        f.Document.Text = f.Document.Text.Replace("Content=\"Go\"", "Content=\"Typed\"", StringComparison.Ordinal);
        await f.Host.SettleAsync();

        host.ShowDesigner();
        await f.Host.SettleAsync();

        var surface = Single<DesignSurface>(f.Host.Window);
        Assert.Contains(surface.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Typed"));
        var designer = f.Vm.ActiveDesigner!;
        var updatedButton = designer.Document.Root.Descendants().Single(e => e.Name.LocalName == "Button");
        Assert.Equal("Typed", updatedButton.Attribute("Content")?.Value);
        Assert.NotSame(originalButton, updatedButton);
        Assert.Same(updatedButton, designer.Selection);
    }
}
