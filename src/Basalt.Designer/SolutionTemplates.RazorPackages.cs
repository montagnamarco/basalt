using System.IO.Compression;
using System.Reflection;
using System.Security;
using Basalt.Core.Platform;

namespace Basalt.Designer;

public static partial class SolutionTemplates
{
    private static bool HasRequiredRazorSupport(ProjectTemplate template) =>
        !template.UsesViews() || BundledRazorPackages.TryFind(template) is not null || RazorVbRoot(template) is not null;

    /// <summary>Whether this .NET 11 template has a bundled runtime that only provides .NET 10 assets.</summary>
    public static bool UsesOlderBundledRuntime(ProjectTemplate template)
    {
        if (template is ProjectTemplate.RazorPagesNet11 or ProjectTemplate.MvcNet11)
            return BundledRazorPackages.TryFind(template)?.HasOlderAspNetCoreRuntime() ?? false;

        if (template != ProjectTemplate.WinFormsAppNet11
            || BasaltWinFormsReference.Current() is not { UsesPackages: true, Packages: { } packages })
            return false;

        return HasOnlyNet10Asset(Path.Combine(packages.Source, $"Basalt.WinForms.{packages.Version}.nupkg"),
                   "System.Windows.Forms.dll")
               || HasOnlyNet10Asset(Path.Combine(packages.Source, $"Basalt.Drawing.{packages.Version}.nupkg"),
                   "System.Drawing.Common.dll");
    }

    private static bool HasOnlyNet10Asset(string package, string assembly)
    {
        try
        {
            using var archive = ZipFile.OpenRead(package);
            return archive.GetEntry($"lib/net10.0/{assembly}") is not null
                && archive.GetEntry($"lib/net11.0/{assembly}") is null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // An unreadable archive is reported by restore, rather than described as a valid older asset.
            return false;
        }
    }

    private static string CopyLocalPackageFeed(
        string projectDirectory, string feedDirectory, string cacheDirectory, IReadOnlyList<string> archives)
    {
        var feed = Directory.CreateDirectory(Path.Combine(projectDirectory, feedDirectory));
        var copiedArchives = new List<string>(archives.Count);
        foreach (var archive in archives)
        {
            var destination = Path.Combine(feed.FullName, Path.GetFileName(archive));
            File.Copy(archive, destination);
            copiedArchives.Add(destination);
        }

        var cacheKey = PackageFeedFingerprint.ForArchives(copiedArchives);
        return $"""

          <PropertyGroup>
            <RestoreAdditionalProjectSources>$(RestoreAdditionalProjectSources);$(MSBuildProjectDirectory)/{feedDirectory}</RestoreAdditionalProjectSources>
            <RestorePackagesPath Condition="'$(RestorePackagesPath)' == ''">$(MSBuildProjectExtensionsPath){cacheDirectory}/{cacheKey}</RestorePackagesPath>
          </PropertyGroup>
        """;
    }

    private sealed record BundledRazorPackages(string Source, string Version)
    {
        private const string Compiler = "Basalt.Razor.Vb";
        private const string AspNetCore = "Basalt.Razor.Vb.AspNetCore";

        private static readonly string? BuiltVersion = typeof(SolutionTemplates).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(attribute => attribute.Key == "BasaltRazorPackageVersion")?.Value;

        public static BundledRazorPackages? TryFind(ProjectTemplate template)
        {
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BASALT_RAZORVB_PATH"))
                || string.IsNullOrEmpty(BuiltVersion))
                return null;

            var configured = Environment.GetEnvironmentVariable("BASALT_RAZORVB_PACKAGES");
            var source = string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(AppContext.BaseDirectory, "RazorPackages")
                : configured;
            var packages = new BundledRazorPackages(Path.GetFullPath(source), BuiltVersion);
            var requiresAspNetCore = template is not (ProjectTemplate.Blazor or ProjectTemplate.BlazorNet11);
            return File.Exists(packages.Archive(Compiler))
                && (!requiresAspNetCore || File.Exists(packages.Archive(AspNetCore)))
                ? packages
                : null;
        }

        public string CopyToProject(string projectDirectory, bool includeAspNetCore)
        {
            string[] archives = includeAspNetCore ? [Archive(Compiler), Archive(AspNetCore)] : [Archive(Compiler)];
            var feed = CopyLocalPackageFeed(projectDirectory, "BasaltRazorPackages", "basalt-razor", archives);
            var version = SecurityElement.Escape(Version);
            var aspNetCore = includeAspNetCore
                ? $"""<PackageReference Include="{AspNetCore}" Version="{version}" />"""
                : "";
            return $"""
            {feed}
              <ItemGroup>
                <PackageReference Include="{Compiler}" Version="{version}" />
                {aspNetCore}
              </ItemGroup>
            """;
        }

        private string Archive(string packageId) => Path.Combine(Source, $"{packageId}.{Version}.nupkg");

        public bool HasOlderAspNetCoreRuntime() =>
            HasOnlyNet10Asset(Archive(AspNetCore), "Basalt.Razor.Vb.AspNetCore.dll");
    }
}
