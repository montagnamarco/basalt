using System.Text.Json;
using System.Diagnostics;
using System.IO.Compression;
using System.Security;
using Basalt.Workspace;

namespace Basalt.Tests;

public sealed class RestoredPackageSnapshotReaderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-assets-snapshot-").FullName;
    private string Project => Path.Combine(_root, "App.vbproj");
    private string Assets => Path.Combine(_root, "obj", "project.assets.json");

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public async Task ReadsPerTargetPackagesKindsAndResolvedDependenciesWithoutRecursion(int schemaVersion)
    {
        await WriteFixtureAsync(schemaVersion);
        var result = await RestoredPackageSnapshotReader.ReadAsync(Project);
        Assert.Equal(RestoredPackageSnapshotUnavailableReason.None, result.UnavailableReason);
        var snapshot = Assert.IsType<RestoredPackageSnapshot>(result.Snapshot);
        Assert.Equal(PathIdentity.Canonical(Project), snapshot.ProjectPath);
        Assert.Equal(PathIdentity.Canonical(Assets), snapshot.AssetsPath);
        Assert.Equal(["net10.0", "net10.0/linux-x64", "net9.0"], snapshot.Targets.Select(target => target.Name));
        var target = snapshot.Targets[0];
        var direct = Assert.Single(target.Packages, package => package.Id == "Alpha");
        var transitive = Assert.Single(target.Packages, package => package.Id == "Beta");
        var implicitPackage = Assert.Single(target.Packages, package => package.Id == "Implicit.Package");
        Assert.Equal(RestoredPackageKind.Direct, direct.Kind);
        Assert.Equal(RestoredPackageKind.Transitive, transitive.Kind);
        Assert.Equal(RestoredPackageKind.Implicit, implicitPackage.Kind);
        var dependency = Assert.Single(direct.Dependencies);
        Assert.Equal("beta", dependency.Id);
        Assert.Equal("[2.0.0, 3.0.0)", dependency.RequestedVersion);
        Assert.Equal("2.1.0", dependency.ResolvedVersion);
        Assert.Equal("1.0.0", Assert.Single(transitive.Dependencies).ResolvedVersion);
        Assert.Null(Assert.Single(implicitPackage.Dependencies).ResolvedVersion);
        Assert.Equal(RestoredPackageKind.Direct, snapshot.Targets[1].Packages[0].Kind);
        Assert.Equal(RestoredPackageKind.Unknown, snapshot.Targets[2].Packages[0].Kind);
    }

    [Fact]
    public async Task MissingUnsupportedAndWrongProjectAreDistinctAndDoNotExposeAssets()
    {
        Assert.Equal(RestoredPackageSnapshotUnavailableReason.Missing,
            (await RestoredPackageSnapshotReader.ReadAsync(Project)).UnavailableReason);
        await WriteFixtureAsync(99);
        Assert.Equal(RestoredPackageSnapshotUnavailableReason.Unsupported,
            (await RestoredPackageSnapshotReader.ReadAsync(Project)).UnavailableReason);
        await WriteFixtureAsync(4, Path.Combine(_root, "Other.vbproj"));
        var wrong = await RestoredPackageSnapshotReader.ReadAsync(Project);
        Assert.Null(wrong.Snapshot);
        Assert.Equal(RestoredPackageSnapshotUnavailableReason.NotOwned, wrong.UnavailableReason);
    }

    [Fact]
    public async Task OwnerAliasFromAssetsIsNotTraversed()
    {
        var alias = Path.Combine(_root, ".", "App.vbproj");
        await WriteFixtureAsync(4, alias);
        var result = await RestoredPackageSnapshotReader.ReadAsync(Project);
        Assert.Null(result.Snapshot);
        Assert.Equal(RestoredPackageSnapshotUnavailableReason.NotOwned, result.UnavailableReason);
    }

    [Fact]
    public async Task DuplicatePackageIdentityWithDifferentVersionsIsNotGuessed()
    {
        await WriteFixtureAsync(4, duplicatePackage: true);
        var result = await RestoredPackageSnapshotReader.ReadAsync(Project);
        Assert.Null(result.Snapshot);
        Assert.Equal(RestoredPackageSnapshotUnavailableReason.Unsupported, result.UnavailableReason);
    }

    [Fact]
    public async Task CancellationPropagates()
    {
        await WriteFixtureAsync(4);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RestoredPackageSnapshotReader.ReadAsync(Project, cancellationToken: cancellation.Token));
    }

    [Fact]
    public async Task VersionFourAliasesWithSameFrameworkRemainSeparate()
    {
        await WriteFixtureAsync(4);
        var contents = await File.ReadAllTextAsync(Assets);
        contents = contents.Replace("net10.0/linux-x64", "alias-two/linux-x64")
            .Replace("\"net10.0\": { \"targetAlias\"", "\"alias-two\": { \"framework\": \"net10.0\", \"dependencies\": {} }, \"net10.0\": { \"targetAlias\"");
        await File.WriteAllTextAsync(Assets, contents);
        var snapshot = Assert.IsType<RestoredPackageSnapshot>((await RestoredPackageSnapshotReader.ReadAsync(Project)).Snapshot);
        Assert.Equal(RestoredPackageKind.Direct, snapshot.Targets[0].Packages[0].Kind);
        Assert.Equal(RestoredPackageKind.Transitive, snapshot.Targets[1].Packages[0].Kind);
    }

    [Fact]
    public async Task VersionThreeConflictingExactKeyAndAliasAreUnknown()
    {
        await WriteFixtureAsync(3);
        var contents = await File.ReadAllTextAsync(Assets);
        contents = contents.Replace("\"net10.0\": { \"targetAlias\"", "\"other\": { \"targetAlias\": \"net10.0\" }, \"net10.0\": { \"targetAlias\"");
        await File.WriteAllTextAsync(Assets, contents);
        var snapshot = Assert.IsType<RestoredPackageSnapshot>((await RestoredPackageSnapshotReader.ReadAsync(Project)).Snapshot);
        Assert.Equal(RestoredPackageKind.Unknown, snapshot.Targets[0].Packages[0].Kind);
    }

    [Theory]
    [InlineData("1.0.0", "https://private.invalid/secret")]
    [InlineData("1.0.0", "1.0.0\\nsecret")]
    public async Task RefusesUnsafeDisplayFields(string original, string replacement)
    {
        await WriteFixtureAsync(4);
        var contents = await File.ReadAllTextAsync(Assets);
        await File.WriteAllTextAsync(Assets, contents.Replace(original, replacement));
        var result = await RestoredPackageSnapshotReader.ReadAsync(Project);
        Assert.Equal(RestoredPackageSnapshotUnavailableReason.Unsupported, result.UnavailableReason);
        Assert.Null(result.Snapshot);
    }

    [Fact]
    public async Task NonNumericSchemaIsUnsupported()
    {
        await WriteFixtureAsync(4);
        var contents = await File.ReadAllTextAsync(Assets);
        await File.WriteAllTextAsync(Assets, contents.Replace("\"version\": 4", "\"version\": \"4\""));
        Assert.Equal(RestoredPackageSnapshotUnavailableReason.Unsupported,
            (await RestoredPackageSnapshotReader.ReadAsync(Project)).UnavailableReason);
    }

    [Fact]
    public async Task RealOfflineSdkRestoreProducesDirectAndTransitivePackages()
    {
        var feed = Path.Combine(_root, "feed");
        var cache = Path.Combine(_root, "packages");
        var httpCache = Path.Combine(_root, "http-cache");
        var config = Path.Combine(_root, "NuGet.Config");
        Directory.CreateDirectory(feed);
        CreatePackage(feed, "Fixture.Beta", null);
        CreatePackage(feed, "Fixture.Alpha", "Fixture.Beta");
        await File.WriteAllTextAsync(config, $"<configuration><packageSources><clear/><add key=\"local\" value=\"{SecurityElement.Escape(feed)}\" /></packageSources></configuration>");
        await File.WriteAllTextAsync(Project, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include=\"Fixture.Alpha\" Version=\"1.0.0\" /></ItemGroup></Project>");
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in new[] { "restore", Project, "--configfile", config, "--packages", cache,
            "--disable-parallel", "-noAutoResponse", "-p:NuGetAudit=false", "-p:ImportDirectoryBuildProps=false",
            "-p:ImportDirectoryBuildTargets=false" }) start.ArgumentList.Add(argument);
        start.Environment["NUGET_PACKAGES"] = cache;
        start.Environment["NUGET_HTTP_CACHE_PATH"] = httpCache;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        await Task.WhenAll(output, errors);
        Assert.Equal(0, process.ExitCode);
        using var assets = JsonDocument.Parse(await File.ReadAllTextAsync(Assets));
        var restore = assets.RootElement.GetProperty("project").GetProperty("restore");
        var configuredFiles = restore.GetProperty("configFilePaths").EnumerateArray().Select(item => item.GetString()).ToArray();
        Assert.Equal([config], configuredFiles);
        var packageFolders = assets.RootElement.GetProperty("packageFolders").EnumerateObject().Select(item => Path.TrimEndingDirectorySeparator(item.Name)).ToArray();
        Assert.Equal([cache], packageFolders);
        var snapshot = Assert.IsType<RestoredPackageSnapshot>((await RestoredPackageSnapshotReader.ReadAsync(Project)).Snapshot);
        var target = Assert.Single(snapshot.Targets);
        var alpha = Assert.Single(target.Packages, package => package.Id == "Fixture.Alpha");
        var beta = Assert.Single(target.Packages, package => package.Id == "Fixture.Beta");
        Assert.Equal(RestoredPackageKind.Direct, alpha.Kind);
        Assert.Equal(RestoredPackageKind.Transitive, beta.Kind);
        Assert.Equal("1.0.0", Assert.Single(alpha.Dependencies).ResolvedVersion);
    }

    private static void CreatePackage(string feed, string id, string? dependency)
    {
        using var archive = ZipFile.Open(Path.Combine(feed, $"{id}.1.0.0.nupkg"), ZipArchiveMode.Create);
        var entry = archive.CreateEntry($"{id}.nuspec");
        using var writer = new StreamWriter(entry.Open());
        var dependencies = dependency is null ? "" : $"<dependencies><group targetFramework=\"net10.0\"><dependency id=\"{dependency}\" version=\"[1.0.0]\" /></group></dependencies>";
        writer.Write($"<package><metadata><id>{id}</id><version>1.0.0</version><authors>Fixture</authors><description>Fixture</description>{dependencies}</metadata></package>");
    }

    [Fact]
    public async Task ExcessDependencyEdgesAreRefused()
    {
        await WriteFixtureAsync(4);
        var contents = await File.ReadAllTextAsync(Assets);
        var many = string.Join(",", Enumerable.Range(0, 513).Select(index => $"\"Dependency{index}\":\"1.0.0\""));
        contents = contents.Replace("\"beta\": \"[2.0.0, 3.0.0)\"", many);
        await File.WriteAllTextAsync(Assets, contents);
        Assert.Equal(RestoredPackageSnapshotUnavailableReason.Unsupported,
            (await RestoredPackageSnapshotReader.ReadAsync(Project)).UnavailableReason);
    }

    [Fact]
    public async Task AggregateSnapshotRecordBudgetIsEnforcedAcrossTargets()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Assets)!);
        var dependencies = string.Join(",", Enumerable.Range(0, 512)
            .Select(index => $"\"D{index}\":\"1.0.0\""));
        var targets = string.Join(",", Enumerable.Range(0, 196)
            .Select(index => $"\"t{index}\":{{\"A/1.0.0\":{{\"type\":\"package\",\"dependencies\":{{{dependencies}}}}}}}"));
        var owner = JsonSerializer.Serialize(Project);
        await File.WriteAllTextAsync(Assets, $"{{\"version\":4,\"targets\":{{{targets}}},\"libraries\":{{\"A/1.0.0\":{{\"type\":\"package\"}}}},\"project\":{{\"restore\":{{\"projectPath\":{owner}}}}}}}");
        Assert.Equal(RestoredPackageSnapshotUnavailableReason.Unsupported,
            (await RestoredPackageSnapshotReader.ReadAsync(Project)).UnavailableReason);
    }

    private async Task WriteFixtureAsync(int schemaVersion, string? owner = null, bool duplicatePackage = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Assets)!);
        await File.WriteAllTextAsync(Project, "<Project />");
        var duplicate = duplicatePackage ? ", \"ALPHA/9.0.0\": { \"type\": \"package\" }" : "";
        var ownerJson = JsonSerializer.Serialize(owner ?? Project);
        await File.WriteAllTextAsync(Assets, $$"""
            {
              "version": {{schemaVersion}},
              "targets": {
                "net10.0": {
                  "Alpha/1.0.0": { "type": "package", "dependencies": { "beta": "[2.0.0, 3.0.0)" } },
                  "Beta/2.1.0": { "type": "package", "dependencies": { "Alpha": "1.0.0" } },
                  "Implicit.Package/1.0.0": { "type": "package", "dependencies": { "Missing": "[4.0.0, )" } } {{duplicate}}
                },
                "net10.0/linux-x64": { "Alpha/1.0.0": { "type": "package" } },
                "net9.0": { "Beta/2.1.0": { "type": "package" } }
              },
              "libraries": {
                "Alpha/1.0.0": { "type": "package" },
                "Beta/2.1.0": { "type": "package" },
                "Implicit.Package/1.0.0": { "type": "package" },
                "ALPHA/9.0.0": { "type": "package" }
              },
              "project": { "restore": { "projectPath": {{ownerJson}}, "sources": { "https://private.invalid/secret": {} } },
                "frameworks": { "net10.0": { "targetAlias": "net10.0", "dependencies": {
                  "Alpha": { "target": "Package", "version": "[1.0.0, )" },
                  "Implicit.Package": { "target": "Package", "version": "[1.0.0, )", "autoReferenced": true }
                } } }
              }
            }
            """);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
