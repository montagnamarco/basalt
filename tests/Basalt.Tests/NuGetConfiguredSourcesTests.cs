using Basalt.Workspace;

namespace Basalt.Tests;

public sealed class NuGetConfiguredSourcesTests
{
    [Fact]
    public async Task ExplicitSyntheticConfigurationListsEnabledHttpsOnlyAndEmptyHasNoFallback()
    {
        var directory = Directory.CreateTempSubdirectory("basalt-source-config-").FullName;
        try
        {
            var config = Path.Combine(directory, "NuGet.Config");
            await File.WriteAllTextAsync(config, """
                <configuration><packageSources><clear />
                  <add key="public" value="https://example.invalid/index.json" />
                  <add key="disabled" value="https://disabled.invalid/index.json" />
                  <add key="local" value="/tmp/feed" />
                </packageSources><disabledPackageSources><add key="disabled" value="true" /></disabledPackageSources></configuration>
                """);
            var sources = new NuGetConfiguredSources();
            Assert.Equal(["https://example.invalid/index.json"],
                (await sources.ListAsync(directory, config)).Select(source => source.AbsoluteUri));
            await File.WriteAllTextAsync(config, "<configuration><packageSources><clear /></packageSources></configuration>");
            Assert.Empty(await sources.ListAsync(directory, config));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ParserRejectsCredentialsQueriesAndUnsupportedSources()
    {
        var sources = NuGetConfiguredSources.Parse("""
            E https://good.invalid/v3
            D https://disabled.invalid/v3
            E https://user:secret@host.invalid/v3
            E https://host.invalid/v3?token=secret
            E https://host.invalid/v3#fragment
            E http://host.invalid/v3
            E /tmp/feed
            """);
        Assert.Equal("https://good.invalid/v3", Assert.Single(sources).AbsoluteUri);
    }

    [Fact]
    public async Task ProcessFailureDoesNotExposeOutputAndCancellationPropagates()
    {
        var failed = new NuGetConfiguredSources((_, _) => Task.FromResult((1, "secret")));
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => failed.ListAsync("/tmp"));
        Assert.DoesNotContain("secret", exception.Message);
        var canceled = new NuGetConfiguredSources((_, token) => Task.FromCanceled<(int, string)>(token));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.ListAsync("/tmp", cancellation.Token));
    }
}
