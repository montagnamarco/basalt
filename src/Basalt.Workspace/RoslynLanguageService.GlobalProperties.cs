using System.Collections.Immutable;

namespace Basalt.Workspace;

/// <summary>Global properties captured for one language-service workspace load.</summary>
public sealed class LanguageServiceGlobalProperties
{
    internal LanguageServiceGlobalProperties(string configuration, ImmutableDictionary<string, string> properties)
    {
        Configuration = configuration;
        Properties = properties;
    }

    /// <summary>The configuration selected when the workspace was loaded.</summary>
    public string Configuration { get; }

    /// <summary>The unescaped global properties used for the workspace load.</summary>
    public ImmutableDictionary<string, string> Properties { get; }
}

public sealed partial class RoslynLanguageService
{
    private LanguageServiceGlobalProperties? _currentGlobalProperties;

    /// <summary>Returns the immutable property snapshot for a successfully loaded workspace.</summary>
    public LanguageServiceGlobalProperties? CurrentGlobalProperties => Volatile.Read(ref _currentGlobalProperties);
}
