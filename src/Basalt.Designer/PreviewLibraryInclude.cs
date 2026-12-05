using Avalonia.Markup.Xaml;

namespace Basalt.Designer;

/// <summary>Loads compiled XAML from a referenced library through the preview's scoped asset resolver.</summary>
public sealed class PreviewLibraryInclude : MarkupExtension
{
    public Uri Source { get; set; } = null!;

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        AvaloniaXamlLoader.Load(serviceProvider, Source);
}
