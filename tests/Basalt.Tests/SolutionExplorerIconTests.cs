using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Basalt.Shell;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;

namespace Basalt.Tests;

/// <summary>
/// The file icons of the Solution Explorer: which key a path or node gets, and what the pixels show.
///
/// Every file type has a mark of its own inside the page, so two types differ by shape and not only by colour: on a
/// selected row every icon takes the selection's foreground, and the mark is all that is left to tell them apart.
/// </summary>
public sealed class SolutionExplorerIconTests : IDisposable
{
    /// <summary>The icons of an icon-sized cell, as the tree draws them.</summary>
    private const int TreeIconSize = 14;

    /// <summary>
    /// How much ink must differ between two icons, in whole inked pixels: the sum over the 14 by 14 icon of the
    /// difference in coverage. The mark inside the page is about 6 by 6 pixels, so a difference of a few pixels is a
    /// mark that moved, and under that it is the same mark.
    /// </summary>
    private const double MinimumShapeDifference = 5;

    private readonly string _root = Directory.CreateTempSubdirectory("basalt-explorericon-").FullName;

    public SolutionExplorerIconTests()
    {
        File.WriteAllText(Path.Combine(_root, "Probe.vbproj"), "<Project />");
        File.WriteAllText(Path.Combine(_root, "Plain.vb"), "Module M\nEnd Module\n");
        File.WriteAllText(Path.Combine(_root, "Form1.vb"), "Public Class Form1\nEnd Class\n");
        File.WriteAllText(Path.Combine(_root, "Form1.Designer.vb"), "Partial Class Form1\nEnd Class\n");
        File.WriteAllText(Path.Combine(_root, "Form1.resx"), "<root />");
        File.WriteAllText(Path.Combine(_root, "Strings.resx"), "<root />");
        File.WriteAllText(Path.Combine(_root, "Index.vbhtml"), "@Code\nEnd Code\n");
        File.WriteAllText(Path.Combine(_root, "notes.zzz"), "plain\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    // ------------------------------------------------------------------
    // Which key a path gets.
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("Program.vb", IconKind.VisualBasicFile)]
    [InlineData("Module1.bas", IconKind.VisualBasicFile)]
    [InlineData("Form1.Designer.vb", IconKind.VisualBasicDesignerFile)]
    [InlineData("FORM1.DESIGNER.VB", IconKind.VisualBasicDesignerFile)]
    [InlineData("Form1.resx", IconKind.ResourceFile)]
    [InlineData("Form1.de.resx", IconKind.ResourceFile)]
    [InlineData("Settings.settings", IconKind.SettingsFile)]
    [InlineData("Application.myapp", IconKind.MyApplicationFile)]
    [InlineData("app.config", IconKind.ConfigFile)]
    [InlineData("App.Config", IconKind.ConfigFile)]
    [InlineData("Basalt.vbproj", IconKind.VisualBasicProjectFile)]
    [InlineData("Basalt.csproj", IconKind.CSharpProjectFile)]
    [InlineData("Basalt.sln", IconKind.Solution)]
    [InlineData("Basalt.slnx", IconKind.Solution)]
    [InlineData("Helper.cs", IconKind.CSharpFile)]
    [InlineData("MainWindow.axaml", IconKind.AvaloniaViewFile)]
    [InlineData("Window1.xaml", IconKind.AvaloniaViewFile)]
    [InlineData("Index.vbhtml", IconKind.RazorViewFile)]
    [InlineData("Counter.vbrazor", IconKind.BlazorComponentFile)]
    [InlineData("About.vbpage", IconKind.RazorPageFile)]
    [InlineData("Index.cshtml", IconKind.RazorFile)]
    [InlineData("Counter.razor", IconKind.RazorFile)]
    [InlineData("appsettings.json", IconKind.JsonFile)]
    [InlineData("layout.xml", IconKind.XmlFile)]
    [InlineData("Directory.Build.props", IconKind.XmlFile)]
    [InlineData("site.css", IconKind.StyleFile)]
    [InlineData("app.js", IconKind.ScriptFile)]
    [InlineData("app.ts", IconKind.ScriptFile)]
    [InlineData("page.html", IconKind.WebFile)]
    [InlineData("query.sql", IconKind.DatabaseFile)]
    [InlineData("store.db", IconKind.DatabaseFile)]
    [InlineData("store.sqlite", IconKind.DatabaseFile)]
    [InlineData("logo.png", IconKind.ImageFile)]
    [InlineData("photo.jpg", IconKind.ImageFile)]
    [InlineData("app.ico", IconKind.ImageFile)]
    [InlineData("art.svg", IconKind.ImageFile)]
    [InlineData("README.md", IconKind.DocumentFile)]
    [InlineData("notes.txt", IconKind.DocumentFile)]
    [InlineData("notes.zzz", IconKind.TextFile)]
    [InlineData("LICENSE", IconKind.TextFile)]
    public void EachFileTypeGetsItsOwnKey(string fileName, IconKind expected)
    {
        Assert.Equal(expected, IdeIcons.ForFile("/a/b/" + fileName));
    }

    [Fact]
    public void TheKeysOfTheFileTypesTheExplorerTellsApartAreAllDifferent()
    {
        var kinds = new Dictionary<string, IconKind>
        {
            ["vb"] = IdeIcons.ForFile("a.vb"),
            ["designer"] = IdeIcons.ForFile("a.Designer.vb"),
            ["resx"] = IdeIcons.ForFile("a.resx"),
            ["settings"] = IdeIcons.ForFile("a.settings"),
            ["myapp"] = IdeIcons.ForFile("a.myapp"),
            ["config"] = IdeIcons.ForFile("a.config"),
            ["vbproj"] = IdeIcons.ForFile("a.vbproj"),
            ["csproj"] = IdeIcons.ForFile("a.csproj"),
            ["sln"] = IdeIcons.ForFile("a.sln"),
            ["cs"] = IdeIcons.ForFile("a.cs"),
            ["axaml"] = IdeIcons.ForFile("a.axaml"),
            ["vbhtml"] = IdeIcons.ForFile("a.vbhtml"),
            ["vbrazor"] = IdeIcons.ForFile("a.vbrazor"),
            ["vbpage"] = IdeIcons.ForFile("a.vbpage"),
            ["cshtml"] = IdeIcons.ForFile("a.cshtml"),
            ["json"] = IdeIcons.ForFile("a.json"),
            ["xml"] = IdeIcons.ForFile("a.xml"),
            ["css"] = IdeIcons.ForFile("a.css"),
            ["js"] = IdeIcons.ForFile("a.js"),
            ["html"] = IdeIcons.ForFile("a.html"),
            ["sql"] = IdeIcons.ForFile("a.sql"),
            ["png"] = IdeIcons.ForFile("a.png"),
            ["md"] = IdeIcons.ForFile("a.md"),
            ["fallback"] = IdeIcons.ForFile("a.zzz")
        };

        var shared = kinds
            .GroupBy(pair => pair.Value)
            .Where(group => group.Count() > 1)
            .Select(group => $"{group.Key}: {string.Join(", ", group.Select(pair => pair.Key))}")
            .ToList();

        Assert.Empty(shared);
    }

    [Fact]
    public void AFormIsToldFromAPlainVbFileByItsDesignerCompanion()
    {
        var explorer = new SolutionExplorerViewModel();
        explorer.Load(Path.Combine(_root, "Probe.vbproj"));
        var project = explorer.Roots[0];

        var form = project.Children.Single(node => node.Name == "Form1.vb");
        var plain = project.Children.Single(node => node.Name == "Plain.vb");
        var designer = form.Children.Single(node => node.Name == "Form1.Designer.vb");
        var formResource = form.Children.Single(node => node.Name == "Form1.resx");
        var looseResource = project.Children.Single(node => node.Name == "Strings.resx");

        Assert.Equal(IconKind.VisualBasicFormFile, ExplorerIcons.For(form));
        Assert.Equal(IconKind.VisualBasicFile, ExplorerIcons.For(plain));
        Assert.Equal(IconKind.VisualBasicDesignerFile, ExplorerIcons.For(designer));
        Assert.Equal(IconKind.ResourceFile, ExplorerIcons.For(formResource));
        Assert.Equal(IconKind.ResourceFile, ExplorerIcons.For(looseResource));
        Assert.Equal(IconKind.RazorViewFile, ExplorerIcons.For(project.Children.Single(node => node.Name == "Index.vbhtml")));
        Assert.Equal(IconKind.TextFile, ExplorerIcons.For(project.Children.Single(node => node.Name == "notes.zzz")));
    }

    [Fact]
    public void ContainersKeepTheirIconsAndProjectFilesWearTheirLanguage()
    {
        var explorer = new SolutionExplorerViewModel();
        explorer.Load(Path.Combine(_root, "Probe.vbproj"));
        var projectNode = new SolutionTreeNode("A", "/a/A/A.vbproj", NodeKind.Project) { FolderPath = "/a/A" };

        Assert.Equal(IconKind.None, ExplorerIcons.For(null));

        // The project opened on its own stands for its file; a project node of a solution stands for its folder.
        Assert.Equal(IconKind.VisualBasicProjectFile, ExplorerIcons.For(explorer.Roots[0]));
        Assert.Equal(IconKind.Project, ExplorerIcons.For(projectNode));
        Assert.Equal(IconKind.CSharpProjectFile, ExplorerIcons.For(new SolutionTreeNode("A", "/a/A.csproj", NodeKind.Project)));
        Assert.Equal(IconKind.Project, ExplorerIcons.For(new SolutionTreeNode("A", "/a/A.proj", NodeKind.Project)));
        Assert.Equal(IconKind.Solution, ExplorerIcons.For(new SolutionTreeNode("A", "/a/A.slnx", NodeKind.Solution)));
        Assert.Equal(IconKind.Folder, ExplorerIcons.For(new SolutionTreeNode("src", "/a/src", NodeKind.Folder)));
    }

    // ------------------------------------------------------------------
    // Colour: each accent is seen on every palette's list surfaces.
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void TheExplorersFileAccentsReachThreeToOneOnEveryPalette()
    {
        var variants = new[]
        {
            ThemeVariant.Light, ThemeVariant.Dark,
            IdeThemes.VisualStudioBlue, IdeThemes.HighContrastLight, IdeThemes.HighContrastDark,
            IdeThemes.SolarizedLight, IdeThemes.SolarizedDark,
        };

        foreach (var variant in variants)
            foreach (var key in new[] { "SideBarBackground", "EditorBackground" })
            {
                var surface = Token(variant, key);

                // The folder is not a file type and keeps the colour it has always had.
                foreach (var kind in Coloured(ExplorerKinds).Where(kind => kind != IconKind.Folder))
                {
                    var accent = IdeIcons.AccentFor(kind)!.Value;
                    var contrast = Raster.Contrast(accent, surface);

                    Assert.True(contrast >= 3.0, $"{kind} is {accent}: {contrast:0.00}:1 on {key} of {variant.Key}.");
                }
            }
    }

    // ------------------------------------------------------------------
    // Shape: the pixels, in both themes.
    // ------------------------------------------------------------------

    [AvaloniaTheory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public async Task EveryFileTypeDrawsADifferentShapeAtTheTreesSize(string theme)
    {
        var variant = Variant(theme);
        using var scope = new ThemeScope(variant);

        // Drawn in the accent-free foreground colour, so only the shape can tell two icons apart: the colour of one
        // type can never make up for a mark that two types share.
        var sheet = await DrawAsync(variant, ExplorerKinds, TreeIconSize, foreground: Token(variant, "EditorForeground"));

        var masks = ExplorerKinds.ToDictionary(kind => kind, kind => sheet.CoverageOf(kind));

        foreach (var kind in ExplorerKinds)
            Assert.True(masks[kind].Sum() > 15, $"{kind} in {theme} draws almost nothing.");

        var tooClose = new List<string>();

        for (var first = 0; first < ExplorerKinds.Length; first++)
            for (var second = first + 1; second < ExplorerKinds.Length; second++)
            {
                var difference = Difference(masks[ExplorerKinds[first]], masks[ExplorerKinds[second]]);

                if (difference < MinimumShapeDifference)
                    tooClose.Add($"{ExplorerKinds[first]} / {ExplorerKinds[second]}: {difference:0.0} pixels");
            }

        Assert.True(tooClose.Count == 0, $"In {theme} these icons are one shape at {TreeIconSize}px: {string.Join("; ", tooClose)}");
    }

    [AvaloniaTheory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public async Task TheFormVbResxAndRazorIconsDifferFromEachOtherAndTheFallbackInTheirColours(string theme)
    {
        var variant = Variant(theme);
        using var scope = new ThemeScope(variant);
        var kinds = new[]
        {
            IconKind.VisualBasicFile, IconKind.VisualBasicFormFile, IconKind.ResourceFile,
            IconKind.RazorViewFile, IconKind.TextFile
        };

        var sheet = await DrawAsync(variant, kinds, TreeIconSize, foreground: null);
        // Each icon's own pixels, as the tree draws them with its accent, differ from every other's.
        for (var first = 0; first < kinds.Length; first++)
            for (var second = first + 1; second < kinds.Length; second++)
            {
                var differing = sheet.PixelsDiffering(kinds[first], kinds[second]);

                Assert.True(differing >= MinimumShapeDifference,
                    $"{kinds[first]} and {kinds[second]} in {theme} differ by only {differing} pixels.");
            }
    }

    [AvaloniaTheory]
    [InlineData("Light", "Plain.vb")]
    [InlineData("Light", "Form1.vb")]
    [InlineData("Light", "Strings.resx")]
    [InlineData("Light", "Index.vbhtml")]
    [InlineData("Light", "notes.zzz")]
    [InlineData("Dark", "Plain.vb")]
    [InlineData("Dark", "Form1.vb")]
    [InlineData("Dark", "Strings.resx")]
    [InlineData("Dark", "Index.vbhtml")]
    [InlineData("Dark", "notes.zzz")]
    public async Task EachIconStaysVisibleOnAFocusedSelectedRow(string theme, string fileName)
    {
        var variant = Variant(theme);
        using var scope = new ThemeScope(variant);
        var shown = Open(variant);

        try
        {
            var node = shown.Vm.Explorer.Roots[0].Children.Single(child => child.Name == fileName);
            shown.Vm.Explorer.SelectedNode = node;
            await SettleAsync(shown.Window);

            var row = await FocusRowAsync(shown.Panel.TreeForTests, node, shown.Window);

            var raster = Raster.Of(shown.Surface);
            var selection = raster.At(Raster.BoundsIn(LayoutRootOf(row), shown.Surface).Right - 2, RowCentreY(row, shown.Surface));

            Assert.True(Raster.Near(selection, Token(variant, "ListActiveSelectionBackground")),
                $"{fileName} in {theme}: the focused selected row is painted {selection}.");

            var contrast = raster.BestContrastAgainst(Raster.BoundsIn(IconOf(row), shown.Surface), selection);

            Assert.True(contrast >= 3.0, $"{fileName} in {theme}: its icon reaches only {contrast:0.00}:1 on the selection {selection}.");
        }
        finally { shown.Window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public async Task OnASelectedRowTheFormVbResxRazorAndFallbackIconsAreStillDifferentShapes(string theme)
    {
        // On the selection every icon is drawn in the one foreground colour, so the shapes are all that is left.
        var variant = Variant(theme);
        using var scope = new ThemeScope(variant);
        var shown = Open(variant);

        try
        {
            var names = new[] { "Plain.vb", "Form1.vb", "Strings.resx", "Index.vbhtml", "notes.zzz" };
            var masks = new Dictionary<string, double[]>();

            foreach (var name in names)
            {
                var node = shown.Vm.Explorer.Roots[0].Children.Single(child => child.Name == name);
                shown.Vm.Explorer.SelectedNode = node;
                await SettleAsync(shown.Window);

                var row = await FocusRowAsync(shown.Panel.TreeForTests, node, shown.Window);

                var raster = Raster.Of(shown.Surface);
                var selection = raster.At(Raster.BoundsIn(LayoutRootOf(row), shown.Surface).Right - 2, RowCentreY(row, shown.Surface));
                masks[name] = CoverageIn(raster, Raster.BoundsIn(IconOf(row), shown.Surface), selection, Token(variant, "ListActiveSelectionForeground"));
            }

            for (var first = 0; first < names.Length; first++)
                for (var second = first + 1; second < names.Length; second++)
                {
                    var difference = Difference(masks[names[first]], masks[names[second]]);

                    Assert.True(difference >= MinimumShapeDifference,
                        $"{names[first]} and {names[second]} on a selected row in {theme} differ by only {difference:0.0} pixels.");
                }
        }
        finally { shown.Window.Close(); }
    }

    // ------------------------------------------------------------------
    // The contact sheet, for looking at the whole set.
    // ------------------------------------------------------------------

    [AvaloniaTheory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public async Task TheContactSheetShowsEveryExplorerIconPlainAndOnASelection(string theme)
    {
        var variant = Variant(theme);
        using var scope = new ThemeScope(variant);

        var sheet = await ContactSheetAsync(variant);

        Assert.True(sheet.PixelSize.Width > 300 && sheet.PixelSize.Height > 300);

        // Set by hand to look at the set; unset in the normal run, which writes nothing outside its sandbox.
        if (Environment.GetEnvironmentVariable("BASALT_ICON_SHEET_DIR") is not { Length: > 0 } directory) return;

        Directory.CreateDirectory(directory);
        sheet.Save(Path.Combine(directory, $"icons-{theme.ToLowerInvariant()}.png"));
    }

    // ------------------------------------------------------------------
    // Helpers.
    // ------------------------------------------------------------------

    /// <summary>Every icon the Solution Explorer can show for a file, one per type.</summary>
    private static readonly IconKind[] ExplorerKinds =
    [
        IconKind.VisualBasicFile, IconKind.VisualBasicFormFile,
        IconKind.VisualBasicDesignerFile, IconKind.ResourceFile, IconKind.SettingsFile, IconKind.MyApplicationFile,
        IconKind.ConfigFile, IconKind.VisualBasicProjectFile, IconKind.CSharpProjectFile, IconKind.Solution,
        IconKind.Project, IconKind.CSharpFile, IconKind.AvaloniaViewFile, IconKind.RazorViewFile,
        IconKind.BlazorComponentFile, IconKind.RazorPageFile, IconKind.RazorFile, IconKind.JsonFile,
        IconKind.XmlFile, IconKind.StyleFile, IconKind.ScriptFile, IconKind.WebFile, IconKind.DatabaseFile,
        IconKind.ImageFile, IconKind.DocumentFile, IconKind.TextFile, IconKind.Folder
    ];

    private static IEnumerable<IconKind> Coloured(IEnumerable<IconKind> kinds) =>
        kinds.Where(kind => IdeIcons.AccentFor(kind) is not null);

    private static ThemeVariant Variant(string name) =>
        name == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light;

    private static Color Token(ThemeVariant variant, string key)
    {
        Assert.True(Application.Current!.TryGetResource(key, variant, out var value), key);
        return (Color)value!;
    }

    /// <summary>How much ink one coverage map has that the other has not, in whole pixels.</summary>
    private static double Difference(double[] first, double[] second)
    {
        var total = 0.0;

        for (var index = 0; index < first.Length; index++)
            total += Math.Abs(first[index] - second[index]);

        return total;
    }

    /// <summary>
    /// How much of each pixel of an area is ink, from 0 (the background) to 1 (the ink colour): how far the pixel has
    /// moved from the background towards the ink. Anti-aliasing makes the strokes of a small icon partial coverage,
    /// which is why this is a measure and not an inked or not inked mask.
    /// </summary>
    private static double[] CoverageIn(Raster raster, PixelRect area, Color background, Color ink)
    {
        var coverage = new double[area.Width * area.Height];
        var full = ColourDistance(ink, background);

        for (var y = 0; y < area.Height; y++)
            for (var x = 0; x < area.Width; x++)
            {
                var pixel = raster.At(area.X + x, area.Y + y);
                coverage[y * area.Width + x] = Math.Min(1.0, ColourDistance(pixel, background) / full);
            }

        return coverage;
    }

    private static double ColourDistance(Color first, Color second) =>
        Math.Abs(first.R - second.R) + Math.Abs(first.G - second.G) + Math.Abs(first.B - second.B);

    private (Window Window, Border Surface, SolutionExplorerPanel Panel, MainWindowViewModel Vm) Open(ThemeVariant variant)
    {
        var vm = new MainWindowViewModel();
        vm.Explorer.Load(Path.Combine(_root, "Probe.vbproj"));

        var panel = new SolutionExplorerPanel(vm);
        var surface = new Border
        {
            Width = 240,
            Height = 260,
            Background = new SolidColorBrush(Token(variant, "SideBarBackground")),
            Child = panel
        };
        var window = new Window { Content = surface, Width = 240, Height = 260 };

        window.Show();
        window.UpdateLayout();

        return (window, surface, panel, vm);
    }

    private static async Task<TreeViewItem> FocusRowAsync(TreeView tree, SolutionTreeNode node, Window window)
    {
        window.Activate();
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        TreeViewItem? row;
        do
        {
            await SettleAsync(window, passes: 1);
            // A disk refresh can rebuild the tree while the window settles.
            row = tree.GetVisualDescendants().OfType<TreeViewItem>()
                .FirstOrDefault(candidate => candidate.DataContext is SolutionTreeNode current
                    && string.Equals(current.Path, node.Path, StringComparison.Ordinal));
            if (row is null || !row.IsEffectivelyVisible || !row.IsEffectivelyEnabled) continue;

            if (!ReferenceEquals(tree.SelectedItem, row.DataContext)) tree.SelectedItem = row.DataContext;
            if (!row.IsKeyboardFocusWithin) row.Focus();
            await SettleAsync(window, passes: 1);
            if (TopLevel.GetTopLevel(row) == window && row.IsSelected && row.IsKeyboardFocusWithin) return row;
        }
        while (deadline.Elapsed < TimeSpan.FromSeconds(5));

        throw new Xunit.Sdk.XunitException($"The row for {node.Name} did not take focus. "
            + $"Window active: {window.IsActive}, row realized: {row is not null}, "
            + $"row attached: {row is not null && TopLevel.GetTopLevel(row) == window}, "
            + $"focused element: {window.FocusManager?.GetFocusedElement()?.GetType().Name ?? "none"}.");
    }

    private static async Task SettleAsync(Window window, int passes = 4)
    {
        for (var pass = 0; pass < passes; pass++)
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(40);
        }

        window.UpdateLayout();
    }

    private static TreeViewItem RowFor(TreeView tree, SolutionTreeNode node) =>
        tree.GetVisualDescendants().OfType<TreeViewItem>().First(item => ReferenceEquals(item.DataContext, node));

    /// <summary>The icon in a row's own header: not the icons of the rows nested under it.</summary>
    private static IconView IconOf(TreeViewItem row) =>
        row.GetVisualDescendants().OfType<IconView>()
            .First(icon => ReferenceEquals(icon.FindAncestorOfType<TreeViewItem>(), row));

    private static Control LayoutRootOf(TreeViewItem row) =>
        row.GetVisualDescendants().OfType<Control>().First(c => c.Name == "PART_LayoutRoot");

    private static int RowCentreY(TreeViewItem row, Visual surface) =>
        (int)Raster.BoundsIn(LayoutRootOf(row), surface).Center.Y;

    /// <summary>Icons drawn in a row on the side bar, each in a cell of its own that can be read back.</summary>
    private sealed class DrawnIcons
    {
        private readonly Raster _raster;
        private readonly Dictionary<IconKind, PixelRect> _cells;
        private readonly Color _background;
        private readonly Color _ink;

        public DrawnIcons(Raster raster, Dictionary<IconKind, PixelRect> cells, Color background, Color ink)
        {
            _raster = raster;
            _cells = cells;
            _background = background;
            _ink = ink;
        }

        public double[] CoverageOf(IconKind kind) => CoverageIn(_raster, _cells[kind], _background, _ink);

        public int PixelsDiffering(IconKind first, IconKind second)
        {
            var count = 0;
            var firstCell = _cells[first];
            var secondCell = _cells[second];

            for (var y = 0; y < firstCell.Height; y++)
                for (var x = 0; x < firstCell.Width; x++)
                {
                    var one = _raster.At(firstCell.X + x, firstCell.Y + y);
                    var other = _raster.At(secondCell.X + x, secondCell.Y + y);
                    var distance = Math.Abs(one.R - other.R) + Math.Abs(one.G - other.G) + Math.Abs(one.B - other.B);

                    if (distance > 60) count++;
                }

            return count;
        }
    }

    private static async Task<DrawnIcons> DrawAsync(ThemeVariant variant, IconKind[] kinds, int size, Color? foreground)
    {
        var background = Token(variant, "SideBarBackground");
        var row = new WrapPanel { Orientation = Orientation.Horizontal };
        var icons = new Dictionary<IconKind, IconView>();

        foreach (var kind in kinds)
        {
            var icon = new IconView
            {
                Kind = kind,
                IconSize = size,
                Margin = new Thickness(4),
                Foreground = foreground is { } colour ? new SolidColorBrush(colour) : null
            };
            icons[kind] = icon;
            row.Children.Add(icon);
        }

        var surface = new Border { Width = 400, Height = 160, Background = new SolidColorBrush(background), Child = row };
        var window = new Window { Content = surface, Width = 400, Height = 160 };

        try
        {
            window.Show();
            await SettleAsync(window);

            var raster = Raster.Of(surface);
            var cells = icons.ToDictionary(pair => pair.Key, pair => Raster.BoundsIn(pair.Value, surface));

            return new DrawnIcons(raster, cells, background, foreground ?? Colors.Black);
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// Every explorer icon with its extension, large and at the tree's size, on the side bar and on the active
    /// selection: one sheet to look at.
    /// </summary>
    private static async Task<RenderTargetBitmap> ContactSheetAsync(ThemeVariant variant)
    {
        const int columns = 4;
        var background = Token(variant, "SideBarBackground");
        var selection = Token(variant, "ListActiveSelectionBackground");
        Assert.True(Application.Current!.TryGetResource("ListActiveSelectionForegroundBrush", variant, out var selectionForeground));
        Assert.True(Application.Current.TryGetResource("EditorForegroundBrush", variant, out var textBrush));

        var grid = new Grid { Margin = new Thickness(12) };

        for (var column = 0; column < columns; column++)
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

        var rows = (ExplorerKinds.Length + columns - 1) / columns;

        for (var row = 0; row < rows; row++)
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        for (var index = 0; index < ExplorerKinds.Length; index++)
        {
            var kind = ExplorerKinds[index];
            var cell = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(8, 6) };

            cell.Children.Add(new IconView { Kind = kind, IconSize = 36, VerticalAlignment = VerticalAlignment.Center });
            cell.Children.Add(new IconView { Kind = kind, IconSize = TreeIconSize, VerticalAlignment = VerticalAlignment.Center });
            cell.Children.Add(new Border
            {
                Background = new SolidColorBrush(selection),
                Padding = new Thickness(4),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new IconView
                {
                    Kind = kind,
                    IconSize = TreeIconSize,
                    Foreground = (IBrush)selectionForeground!
                }
            });
            cell.Children.Add(new TextBlock
            {
                Text = kind.ToString().Replace("File", ""),
                FontSize = 11,
                Width = 120,
                Foreground = (IBrush)textBrush!,
                VerticalAlignment = VerticalAlignment.Center
            });

            Grid.SetColumn(cell, index % columns);
            Grid.SetRow(cell, index / columns);
            grid.Children.Add(cell);
        }

        var surface = new Border { Background = new SolidColorBrush(background), Child = grid };
        var window = new Window { Content = surface, SizeToContent = SizeToContent.WidthAndHeight };

        try
        {
            window.Show();
            await SettleAsync(window);

            // Twice the logical size, so a 14 pixel icon can be read on the sheet.
            var bitmap = new RenderTargetBitmap(
                new PixelSize((int)Math.Ceiling(surface.Bounds.Width) * 2, (int)Math.Ceiling(surface.Bounds.Height) * 2),
                new Vector(192, 192));
            bitmap.Render(surface);

            return bitmap;
        }
        finally { window.Close(); }
    }
}
