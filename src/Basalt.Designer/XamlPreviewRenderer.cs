using System.Reflection;
using System.Runtime.Loader;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Markup.Xaml.XamlIl.Runtime;
using Avalonia.Media;
using Avalonia.Styling;
using Basalt.Designer.Model;

namespace Basalt.Designer;

public sealed record PreviewResult(Control? Root, string? Error)
{
    public bool Succeeded => Root is not null;
    public IBrush? WindowBackground { get; init; }
    public ThemeVariant? WindowThemeVariant { get; init; }
    public Size? WindowSize { get; init; }
    internal IResourceDictionary? ApplicationResources { get; init; }
    internal IReadOnlyList<IStyle> ApplicationStyles { get; init; } = [];
    internal ThemeVariant? ApplicationThemeVariant { get; init; }

    public Control? CreatePresentation()
    {
        var themeVariant = WindowThemeVariant is not null && WindowThemeVariant != ThemeVariant.Default
            ? WindowThemeVariant
            : ApplicationThemeVariant;
        var hasExplicitTheme = themeVariant is not null && themeVariant != ThemeVariant.Default;
        if (Root is null || (!hasExplicitTheme && WindowSize is null && ApplicationResources is null
            && ApplicationStyles.Count == 0))
            return Root;

        Decorator presentation = hasExplicitTheme
            ? new ThemeVariantScope { RequestedThemeVariant = themeVariant! }
            : new Decorator();

        // The size belongs to the window's layout slot. The child keeps its own
        // size, alignment and bindings inside that slot.
        if (WindowSize is { } size)
        {
            presentation.Width = size.Width;
            presentation.Height = size.Height;
            if (!double.IsNaN(size.Width)) presentation.HorizontalAlignment = HorizontalAlignment.Left;
            if (!double.IsNaN(size.Height)) presentation.VerticalAlignment = VerticalAlignment.Top;
        }

        if (ApplicationResources is not null)
            presentation.Resources = ApplicationResources;

        foreach (var style in ApplicationStyles)
            presentation.Styles.Add(style);

        presentation.Child = Root;

        return presentation;
    }
}

/// <summary>
/// Instantiates the user's XAML using the real Avalonia engine, in-process.
///
/// This is why the IDE is itself an Avalonia application: the preview is not an
/// approximation redrawn on a canvas, but the authentic visual tree, with the
/// same styles, layout and themes the application will have at runtime.
/// </summary>
public sealed class XamlPreviewRenderer
{
    private static readonly string[] ProjectCompilerCacheFields =
    [
        "_sreTypeSystem", "_sreMappings", "_sreEmitMappings", "_sreXmlns",
        "_sreContextType", "_sreBuilder", "_sreAsm", "_ignoresAccessChecksFromAttribute"
    ];

    /// <summary>
    /// Assembly of the user's project, needed to resolve the custom controls
    /// and converters referenced by the XAML. If it is null, only Avalonia's
    /// built-in controls can be rendered.
    /// </summary>
    public Assembly? LocalAssembly { get; set; }
    internal string? ApplicationMarkup { get; set; }
    internal IReadOnlyDictionary<string, string>? ApplicationIncludes { get; set; }
    internal IReadOnlyDictionary<string, string>? LinkedSources { get; set; }
    internal string? ProjectAssemblyName { get; set; }

    private string? PreviewAssemblyName => LocalAssembly?.GetName().Name ?? ProjectAssemblyName;

    public PreviewResult Render(XamlDocument document, string? projectDirectory = null, string? linkedProjectFilePath = null) =>
        Render(document.ToXaml(), GetDocumentUri(linkedProjectFilePath ?? document.FilePath, projectDirectory),
            projectDirectory, linkedProjectFilePath ?? document.FilePath);

    public async Task<PreviewResult> RenderAsync(XamlDocument document, string? projectDirectory,
        CancellationToken cancellationToken, string? linkedProjectFilePath = null)
    {
        var xaml = document.ToXaml();
        var sourcePath = linkedProjectFilePath ?? document.FilePath;
        var documentUri = GetDocumentUri(sourcePath, projectDirectory);
        IReadOnlyDictionary<string, string>? includes = null;
        ApplicationSource? applicationSource = null;
        var readApplicationSource = ApplicationMarkup is null;
        var readViewIncludes = documentUri is not null && sourcePath is not null
            && (xaml.Contains("ResourceInclude", StringComparison.Ordinal)
                || xaml.Contains("StyleInclude", StringComparison.Ordinal));

        if (projectDirectory is not null && (readApplicationSource || readViewIncludes))
        {
            var assemblyName = PreviewAssemblyName;
            var linkedSources = LinkedSources;
            try
            {
                (applicationSource, includes) = await Task.Run(() =>
                {
                    var application = readApplicationSource
                        ? ReadApplicationSource(projectDirectory, assemblyName, linkedSources, cancellationToken)
                        : null;
                    var view = readViewIncludes
                        ? AvaloniaPreviewMarkup.ReadIncludes(projectDirectory, sourcePath!, xaml, assemblyName,
                            cancellationToken, linkedSources)
                        : null;
                    return (application, view);
                }, cancellationToken);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return new PreviewResult(null, Describe(exception));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Render(xaml, documentUri, projectDirectory, viewIncludes: includes,
            applicationSource: applicationSource);
    }

    private sealed record ApplicationSource(string Path, string Markup, IReadOnlyDictionary<string, string> Includes);

    private static ApplicationSource? ReadApplicationSource(string projectDirectory, string? assemblyName,
        IReadOnlyDictionary<string, string>? linkedSources, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var applicationPath = Path.Combine(projectDirectory, "App.axaml");
        var physicalPath = AvaloniaPreviewMarkup.GetPhysicalPath(applicationPath, linkedSources);
        if (!File.Exists(physicalPath))
        {
            applicationPath = Path.Combine(projectDirectory, "App.xaml");
            physicalPath = AvaloniaPreviewMarkup.GetPhysicalPath(applicationPath, linkedSources);
            if (!File.Exists(physicalPath)) return null;
        }

        var markup = File.ReadAllText(physicalPath);
        var includes = AvaloniaPreviewMarkup.ReadIncludes(
            projectDirectory, applicationPath, markup, assemblyName, cancellationToken, linkedSources);
        return new ApplicationSource(applicationPath, markup, includes);
    }

    private Uri? GetDocumentUri(string? filePath, string? projectDirectory)
    {
        if (filePath is null || projectDirectory is null)
            return null;

        var relativePath = Path.GetRelativePath(projectDirectory, filePath);
        var pathSegments = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Path.IsPathRooted(relativePath) || pathSegments[0] == "..")
            return null;

        var assetPath = string.Join("/", pathSegments.Select(Uri.EscapeDataString));
        // The grouped loader can resolve source dictionaries before a project assembly exists.
        var assemblyName = PreviewAssemblyName ?? "basalt-preview";
        return new Uri($"avares://{assemblyName}/{assetPath}", UriKind.Absolute);
    }

    /// <summary>
    /// Removes x:Class from the document to be rendered.
    ///
    /// The XAML loader requires the code-behind type to already exist in the
    /// loaded assembly. At design time that is almost never the case: the window
    /// is new, or was modified after the last build. Since the preview shows only
    /// the visual tree, the attribute can be dropped without any loss.
    /// </summary>
    private string PrepareMarkup(string xaml)
    {
        try
        {
            var xml = XDocument.Parse(xaml, LoadOptions.PreserveWhitespace);
            xml.Root?.Attribute(XamlDocument.XamlNs + "Class")?.Remove();
            if (xml.Root is { } root && LocalAssembly is { } assembly)
            {
                BindLocalElements(root, assembly);
                BindLibraryIncludes(root, assembly);
            }

            return xml.ToString(SaveOptions.DisableFormatting);
        }
        catch (System.Xml.XmlException)
        {
            // Let the Avalonia loader report malformed markup with its source location.
            return xaml;
        }
    }

    private static void BindLibraryIncludes(XElement root, Assembly assembly)
    {
        if (AssemblyLoadContext.GetLoadContext(assembly) is not { IsCollectible: true } context)
            return;

        XNamespace avalonia = "https://github.com/avaloniaui";
        XNamespace preview = $"clr-namespace:{typeof(PreviewLibraryInclude).Namespace};assembly={typeof(PreviewLibraryInclude).Assembly.GetName().Name}";
        foreach (var element in root.DescendantsAndSelf())
        {
            if ((element.Name != avalonia + "ResourceInclude" && element.Name != avalonia + "StyleInclude")
                || (string?)element.Attribute("Source") is not { } source
                || !Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Scheme != "avares"
                || string.Equals(uri.Host, assembly.GetName().Name, StringComparison.OrdinalIgnoreCase))
                continue;

            var dependency = Avalonia.Platform.AssetLoader.GetAssembly(uri);
            if (dependency is null || AssemblyLoadContext.GetLoadContext(dependency) != context)
                continue;

            if (root.GetPrefixOfNamespace(preview) is null)
            {
                var prefix = "basaltPreview";
                while (root.GetNamespaceOfPrefix(prefix) is not null)
                    prefix += "_";
                root.SetAttributeValue(XNamespace.Xmlns + prefix, preview.NamespaceName);
            }

            // The compiler can bind an ordinary include to a previous assembly with the same name.
            element.Name = preview + nameof(PreviewLibraryInclude);
        }
    }

    private static void BindLocalElements(XElement root, Assembly assembly)
    {
        const string usingPrefix = "using:";
        var availablePrefixIndex = 0;
        var declaredPrefixes = root.DescendantsAndSelf()
            .SelectMany(element => element.Attributes().Where(attribute => attribute.IsNamespaceDeclaration))
            .Select(attribute => attribute.Name.LocalName)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var element in root.DescendantsAndSelf())
        {
            var xamlNamespace = element.Name.NamespaceName;
            if (!xamlNamespace.StartsWith(usingPrefix, StringComparison.Ordinal)) continue;

            var clrNamespace = xamlNamespace[usingPrefix.Length..];
            var typeName = $"{clrNamespace}.{element.Name.LocalName}";
            if (assembly.GetType(typeName, throwOnError: false) is null) continue;

            // A using namespace can resolve against an older assembly still retained by the visual tree.
            // Qualify only types this build supplies, so the same namespace can also contain library controls.
            var qualifiedNamespace = XNamespace.Get($"clr-namespace:{clrNamespace}");
            if (root.GetPrefixOfNamespace(qualifiedNamespace) is null)
            {
                string prefix;
                do { prefix = $"preview{availablePrefixIndex++}"; } while (!declaredPrefixes.Add(prefix));
                root.SetAttributeValue(XNamespace.Xmlns + prefix, qualifiedNamespace.NamespaceName);
            }

            element.Name = qualifiedNamespace + element.Name.LocalName;
        }
    }

    public PreviewResult Render(string xaml) => Render(xaml, null);

    private PreviewResult Render(string xaml, Uri? documentUri, string? projectDirectory = null, string? sourcePath = null,
        IReadOnlyDictionary<string, string>? viewIncludes = null, ApplicationSource? applicationSource = null)
    {
        try
        {
            using var reflectionContext = AssemblyLoadContext.EnterContextualReflection(LocalAssembly);
            using var projectAssets = ProjectPreviewAssets.Enter(LocalAssembly);
            var configuration = new RuntimeXamlLoaderConfiguration
            {
                // In design mode Avalonia applies the d:DesignWidth and
                // d:DesignHeight attributes and does not run the initialization
                // code reserved for runtime.
                DesignMode = true,
                LocalAssembly = LocalAssembly
            };

            if (sourcePath is not null && projectDirectory is not null && ApplicationMarkup is null)
                applicationSource ??= ReadApplicationSource(
                    projectDirectory, PreviewAssemblyName, LinkedSources, CancellationToken.None);

            var applicationUri = projectDirectory is null
                ? null
                : GetDocumentUri(applicationSource?.Path ?? Path.Combine(projectDirectory, "App.axaml"), projectDirectory);
            var application = (ApplicationMarkup ?? applicationSource?.Markup) is { } markup && applicationUri is not null
                ? LoadApplication(markup, applicationUri, projectDirectory, configuration,
                    ApplicationIncludes ?? applicationSource?.Includes)
                : null;
            var document = new RuntimeXamlLoaderDocument(PrepareMarkup(xaml))
            {
                BaseUri = documentUri,
                ServiceProvider = application is null ? null : new ApplicationResourceServices(application)
            };
            viewIncludes ??= projectDirectory is not null && sourcePath is not null && documentUri is not null
                ? AvaloniaPreviewMarkup.ReadIncludes(projectDirectory, sourcePath, xaml, PreviewAssemblyName,
                    linkedSources: LinkedSources)
                : null;
            var instance = LoadWithIncludes(document, configuration, projectDirectory, viewIncludes);

            // A window cannot be hosted inside another window: for the preview
            // its content is shown instead.
            var preview = instance switch
            {
                Window window => new PreviewResult(UnwrapWindow(window), null)
                {
                    WindowBackground = window.IsSet(Window.BackgroundProperty) ? window.Background : null,
                    WindowThemeVariant = window.RequestedThemeVariant,
                    WindowSize = new Size(
                        window.IsSet(Design.WidthProperty) ? Design.GetWidth(window) : window.Width,
                        window.IsSet(Design.HeightProperty) ? Design.GetHeight(window) : window.Height)
                },
                Control control => new PreviewResult(control, null),
                _ => new PreviewResult(null, $"The root of the document is not a control: {instance?.GetType().Name ?? "null"}.")
            };

            if (application is null || !preview.Succeeded)
                return preview;

            // Dynamic resources follow the logical tree after the XAML loader has finished.
            var resources = application.Resources;
            application.Resources = new ResourceDictionary();

            var applicationStyles = application.Styles.ToArray();
            application.Styles.Clear();
            return preview with
            {
                ApplicationResources = resources.HasResources || resources.ThemeDictionaries.Count != 0 ? resources : null,
                ApplicationStyles = applicationStyles,
                ApplicationThemeVariant = application.RequestedThemeVariant
            };
        }
        catch (Exception ex)
        {
            // While typing, the XAML is almost always temporarily invalid: the
            // error should be displayed, not propagated.
            return new PreviewResult(null, Describe(ex));
        }
        finally
        {
            ResetProjectCompilerCache();
        }
    }

    private void ResetProjectCompilerCache()
    {
        if (LocalAssembly is null || AssemblyLoadContext.GetLoadContext(LocalAssembly) is not { IsCollectible: true } context)
            return;

        var hostLoader = typeof(AvaloniaRuntimeXamlLoader);
        var loader = context.Assemblies.FirstOrDefault(assembly => assembly.FullName == hostLoader.Assembly.FullName);
        var compiler = loader?.GetType("Avalonia.Markup.Xaml.XamlIl.AvaloniaXamlIlRuntimeCompiler");
        if (compiler is null)
            return;

        // Avalonia collects process-wide assembly metadata into the compiler's
        // static cache. Release it once the preview has been instantiated so
        // this build does not keep earlier preview assemblies alive.
        var fields = ProjectCompilerCacheFields
            .Select(name => compiler.GetField(name, BindingFlags.Static | BindingFlags.NonPublic))
            .ToArray();
        if (fields.Any(field => field is null || field.IsInitOnly || field.FieldType.IsValueType))
            return;

        foreach (var field in fields)
            field!.SetValue(null, null);
    }

    private Application? LoadApplication(string markup, Uri applicationUri, string? projectDirectory,
        RuntimeXamlLoaderConfiguration configuration, IReadOnlyDictionary<string, string>? includes)
    {
        var document = new RuntimeXamlLoaderDocument(PrepareMarkup(markup)) { BaseUri = applicationUri };
        return LoadWithIncludes(document, configuration, projectDirectory, includes) as Application;
    }

    private object? LoadWithIncludes(RuntimeXamlLoaderDocument document, RuntimeXamlLoaderConfiguration configuration,
        string? projectDirectory, IReadOnlyDictionary<string, string>? includes)
    {
        if (includes is not { Count: > 0 })
            return LoadMarkup(document, configuration);

        var documents = new List<RuntimeXamlLoaderDocument> { document };
        foreach (var (path, includedMarkup) in includes)
            documents.Add(new RuntimeXamlLoaderDocument(PrepareMarkup(includedMarkup))
            {
                BaseUri = GetDocumentUri(path, projectDirectory)
            });

        var compiler = GetProjectCompiler();
        if (compiler is null)
            return AvaloniaRuntimeXamlLoader.LoadGroup(documents, configuration)[0];

        var loadGroup = compiler.GetMethod(nameof(AvaloniaRuntimeXamlLoader.LoadGroup),
            [typeof(IReadOnlyCollection<RuntimeXamlLoaderDocument>), typeof(RuntimeXamlLoaderConfiguration)])!;
        var loaded = (IReadOnlyList<object?>)loadGroup.Invoke(null, [documents, configuration])!;
        return loaded[0];
    }

    private sealed class ApplicationResourceServices(Application application)
        : IServiceProvider, IAvaloniaXamlIlParentStackProvider
    {
        public IEnumerable<object> Parents => [application];

        public object? GetService(Type serviceType) =>
            serviceType == typeof(IAvaloniaXamlIlParentStackProvider) ? this : null;
    }

    /// <summary>Extracts a window's content for the preview.</summary>
    /// <remarks>
    /// An empty window gets an empty panel rather than nothing: returning
    /// null left the surface with no control and no error to show either, so
    /// a new file looked exactly like a designer that had broken. The panel
    /// is also somewhere to drop the first control, which an empty window
    /// otherwise has no room for.
    /// </remarks>
    private static Control UnwrapWindow(Window window)
    {
        var windowContent = window.Content;
        var template = window.ContentTemplate;
        var dataContext = window.IsSet(Design.DataContextProperty)
            ? Design.GetDataContext(window)
            : window.DataContext;

        window.Content = null;

        var content = windowContent switch
        {
            Control control => control,
            null when template is null => new Panel(),
            _ => new ContentPresenter { Content = windowContent, ContentTemplate = template }
        };

        // After reparenting, bindings no longer inherit the Window's data context.
        if (dataContext is not null && !content.IsSet(Control.DataContextProperty))
            content.DataContext = dataContext;

        if (window.IsSet(Control.FlowDirectionProperty) && !content.IsSet(Control.FlowDirectionProperty))
            content.FlowDirection = window.FlowDirection;

        // Avalonia takes the first matching template, so the content's own templates stay first.
        foreach (var inheritedTemplate in window.DataTemplates)
            content.DataTemplates.Add(inheritedTemplate);

        if (window.Resources.HasResources || window.Resources.ThemeDictionaries.Count != 0)
        {
            // The preview no longer inherits resources from the original Window.
            // Merge its dictionary first so resources declared by the content still win.
            var resources = window.Resources;
            window.Resources = new ResourceDictionary();
            content.Resources.MergedDictionaries.Insert(0, resources);
        }

        if (window.Styles.Count != 0)
        {
            // The content's own styles follow the original Window styles in the cascade.
            var inheritedStyles = window.Styles.ToArray();
            window.Styles.Clear();
            for (var index = 0; index < inheritedStyles.Length; index++)
                content.Styles.Insert(index, inheritedStyles[index]);
        }

        return content;
    }

    private object LoadMarkup(RuntimeXamlLoaderDocument document, RuntimeXamlLoaderConfiguration configuration)
    {
        var compiler = GetProjectCompiler();
        if (compiler is null)
            return AvaloniaRuntimeXamlLoader.Load(document, configuration);

        var load = compiler.GetMethod(nameof(AvaloniaRuntimeXamlLoader.Load),
            [typeof(RuntimeXamlLoaderDocument), typeof(RuntimeXamlLoaderConfiguration)])!;
        return load.Invoke(null, [document, configuration])!;
    }

    private Type? GetProjectCompiler()
    {
        if (LocalAssembly is null || AssemblyLoadContext.GetLoadContext(LocalAssembly) is not { IsCollectible: true } context)
            return null;

        // A fresh compiler module keeps generated references from binding to the previous build.
        var hostLoader = typeof(AvaloniaRuntimeXamlLoader);
        var compilerAssembly = context.Assemblies.FirstOrDefault(assembly => assembly.FullName == hostLoader.Assembly.FullName)
            ?? context.LoadFromAssemblyPath(hostLoader.Assembly.Location);
        return compilerAssembly.GetType(hostLoader.FullName!, throwOnError: true)!;
    }

    private static string Describe(Exception ex)
    {
        // The XAML loader's exceptions wrap the real cause.
        var message = ex.Message;
        for (var inner = ex.InnerException; inner is not null; inner = inner.InnerException)
            message += $"\n  → {inner.Message}";
        return message;
    }
}
