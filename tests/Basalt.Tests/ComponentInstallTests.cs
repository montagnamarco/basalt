using System.Net;
using Basalt.Workspace.Ai.Install;

namespace Basalt.Tests;

/// <summary>
/// Downloading a component from GitHub into the IDE's own folder.
///
/// Every test talks to a fake GitHub. What matters is what is asked of the
/// network and when, and what is left on disk when something goes wrong: a
/// half-installed or unverified program in the data folder is the failure
/// that cannot be allowed.
/// </summary>
public sealed class ComponentInstallTests : IDisposable
{
    private const string LanguageServerRepository = "github/copilot-language-server-release";
    private const string CliRepository = "github/copilot-cli";

    private static readonly ComponentDescriptor LanguageServer = ComponentCatalog.CopilotLanguageServer;

    private readonly ComponentFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private static string ServerAsset(string version) => $"copilot-language-server-darwin-arm64-{version}.zip";

    private static FakeAsset ServerRelease(string version, byte[]? archive = null, string? digest = "")
    {
        archive ??= TestArchives.Zip(TestArchives.Program());

        return new FakeAsset(ServerAsset(version), archive, digest == "" ? FakeGitHub.DigestOf(archive) : digest);
    }

    private FakeGitHub PublishServer(string version = "1.583.0", FakeAsset? asset = null)
    {
        var github = new FakeGitHub();

        github.Publish(LanguageServerRepository, version, asset ?? ServerRelease(version));

        return github;
    }

    [Fact]
    public async Task TheOfferIsMadeBeforeAnyByteOfTheProgramIsFetched()
    {
        var github = PublishServer();
        using var installer = _folder.Installer(github);

        var offer = await installer.ResolveLatestAsync(LanguageServer);

        Assert.Equal("1.583.0", offer.Version);
        Assert.Equal(ServerAsset("1.583.0"), offer.AssetName);
        Assert.Equal("github.com", offer.SourceHost);
        Assert.Equal(LanguageServer.LicenseUrl, offer.LicenseUrl);
        Assert.True(offer.SizeBytes > 0);
        Assert.StartsWith(_folder.Root, offer.InstallFolder, StringComparison.Ordinal);

        // The metadata was read; the archive was not asked for, nor anything on a download host.
        Assert.Empty(github.AssetRequests);
        Assert.Empty(_folder.Files());
    }

    [Fact]
    public async Task InstallsTheVerifiedArchiveIntoAVersionedFolder()
    {
        var github = PublishServer();
        using var installer = _folder.Installer(github);
        var offer = await installer.ResolveLatestAsync(LanguageServer);
        var phases = new List<InstallPhase>();

        var installed = await installer.InstallAsync(offer, new SyncProgress<InstallProgress>(p => phases.Add(p.Phase)));

        Assert.Equal("1.583.0", installed.Version);
        Assert.True(File.Exists(installed.ExecutablePath));
        Assert.Equal(
            Path.Combine(_folder.Root, "copilot-language-server", "1.583.0", "copilot-language-server"),
            installed.ExecutablePath);

        Assert.Equal(installed, installer.GetInstalled(LanguageServer));
        Assert.Contains(InstallPhase.Downloading, phases);
        Assert.Contains(InstallPhase.Verifying, phases);
        Assert.Contains(InstallPhase.Extracting, phases);

        // The download went through GitHub's redirect to its storage host, and nowhere else.
        Assert.All(github.Requests, uri => Assert.Contains("github", uri.Host, StringComparison.Ordinal));
        Assert.DoesNotContain(_folder.Files(), file => file.Contains(".staging", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheProgramIsExecutableEvenWhenTheArchiveForgotTheBit()
    {
        if (OperatingSystem.IsWindows()) return;

        var archive = TestArchives.Zip(TestArchives.Program());
        var github = PublishServer(asset: ServerRelease("1.583.0", archive));
        using var installer = _folder.Installer(github);

        var installed = await installer.InstallAsync(await installer.ResolveLatestAsync(LanguageServer));

#pragma warning disable CA1416 // Guarded above.
        Assert.True(File.GetUnixFileMode(installed.ExecutablePath).HasFlag(UnixFileMode.UserExecute));
#pragma warning restore CA1416
    }

    [Fact]
    public async Task AWrongDigestIsRefusedAndNothingIsLeftBehind()
    {
        var wrong = "sha256:" + new string('0', 64);
        var github = PublishServer(asset: ServerRelease("1.583.0", digest: wrong));
        using var installer = _folder.Installer(github);
        var offer = await installer.ResolveLatestAsync(LanguageServer);

        var failure = await Assert.ThrowsAsync<ComponentInstallException>(() => installer.InstallAsync(offer));

        Assert.Equal(ComponentInstallError.ChecksumMismatch, failure.Reason);
        Assert.Null(installer.GetInstalled(LanguageServer));
        Assert.Empty(_folder.Files());
    }

    [Fact]
    public async Task AReleaseWithNothingToVerifyAgainstIsNotOffered()
    {
        var github = PublishServer(asset: ServerRelease("1.583.0", digest: null));
        using var installer = _folder.Installer(github);

        var failure = await Assert.ThrowsAsync<ComponentInstallException>(
            () => installer.ResolveLatestAsync(LanguageServer));

        Assert.Equal(ComponentInstallError.NoChecksum, failure.Reason);
        Assert.Empty(github.AssetRequests);
    }

    [Fact]
    public async Task AChecksumFileStandsInWhenTheReleasePublishesNoDigest()
    {
        var program = TestArchives.Program("copilot");
        var archive = TestArchives.TarGz(program);
        var sums = $"{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(archive))}  copilot-darwin-arm64.tar.gz\n"
                   + new string('a', 64) + "  copilot-linux-x64.tar.gz\n";

        var github = new FakeGitHub();
        github.Publish(
            CliRepository,
            "v1.0.129",
            new FakeAsset("copilot-darwin-arm64.tar.gz", archive, null),
            new FakeAsset("SHA256SUMS.txt", System.Text.Encoding.UTF8.GetBytes(sums), null));

        using var installer = _folder.Installer(github);
        var offer = await installer.ResolveLatestAsync(ComponentCatalog.CopilotCli);

        Assert.Equal("1.0.129", offer.Version);
        Assert.Null(offer.ExpectedSha256);
        Assert.NotNull(offer.ChecksumUrl);

        var installed = await installer.InstallAsync(offer);

        Assert.Equal("copilot", Path.GetFileName(installed.ExecutablePath));
        Assert.True(File.Exists(installed.ExecutablePath));
    }

    [Fact]
    public async Task AChecksumFileThatDoesNotListTheAssetRefusesTheInstall()
    {
        var archive = TestArchives.TarGz(TestArchives.Program("copilot"));
        var github = new FakeGitHub();
        github.Publish(
            CliRepository,
            "v1.0.129",
            new FakeAsset("copilot-darwin-arm64.tar.gz", archive, null),
            new FakeAsset("SHA256SUMS.txt", System.Text.Encoding.UTF8.GetBytes(new string('b', 64) + "  something-else.zip\n"), null));

        using var installer = _folder.Installer(github);
        var offer = await installer.ResolveLatestAsync(ComponentCatalog.CopilotCli);

        var failure = await Assert.ThrowsAsync<ComponentInstallException>(() => installer.InstallAsync(offer));

        Assert.Equal(ComponentInstallError.NoChecksum, failure.Reason);
        Assert.Empty(_folder.Files());
    }

    [Fact]
    public async Task AnArchiveEntryThatLeavesTheFolderIsRefused()
    {
        var evil = TestArchives.Zip(TestArchives.Program(), new ArchiveFile("../escaped.txt", [1]));
        var github = PublishServer(asset: ServerRelease("1.583.0", evil));
        using var installer = _folder.Installer(github);
        var offer = await installer.ResolveLatestAsync(LanguageServer);

        var failure = await Assert.ThrowsAsync<ComponentInstallException>(() => installer.InstallAsync(offer));

        Assert.Equal(ComponentInstallError.UnsafeArchive, failure.Reason);
        Assert.False(File.Exists(Path.Combine(_folder.Root, "escaped.txt")));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(_folder.Root)!, "escaped.txt")));
        Assert.Null(installer.GetInstalled(LanguageServer));
        Assert.Empty(_folder.Files());
    }

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("C:/Windows/evil.dll")]
    [InlineData("a/../../b")]
    public async Task AbsoluteAndNestedTraversalNamesAreRefused(string name)
    {
        var evil = TestArchives.Zip(TestArchives.Program(), new ArchiveFile(name, [1]));
        var github = PublishServer(asset: ServerRelease("1.583.0", evil));
        using var installer = _folder.Installer(github);
        var offer = await installer.ResolveLatestAsync(LanguageServer);

        var failure = await Assert.ThrowsAsync<ComponentInstallException>(() => installer.InstallAsync(offer));

        Assert.Equal(ComponentInstallError.UnsafeArchive, failure.Reason);
        Assert.Empty(_folder.Files());
    }

    [Fact]
    public async Task ASymbolicLinkThatEscapesTheFolderIsRefused()
    {
        if (OperatingSystem.IsWindows()) return;

        var archive = TestArchives.TarGzWithSymlink("copilot", "/usr/bin/true");
        var github = new FakeGitHub();
        github.Publish(
            CliRepository,
            "v1.0.129",
            new FakeAsset("copilot-darwin-arm64.tar.gz", archive, FakeGitHub.DigestOf(archive)));

        using var installer = _folder.Installer(github);
        var offer = await installer.ResolveLatestAsync(ComponentCatalog.CopilotCli);

        var failure = await Assert.ThrowsAsync<ComponentInstallException>(() => installer.InstallAsync(offer));

        Assert.Equal(ComponentInstallError.UnsafeArchive, failure.Reason);
        Assert.Empty(_folder.Files());
    }

    [Fact]
    public async Task AnArchiveThatExpandsPastTheBudgetIsStopped()
    {
        // A megabyte of zeros is a few hundred bytes zipped: the size the archive declares says nothing about what it unpacks to.
        var bomb = TestArchives.Zip(TestArchives.Program(), new ArchiveFile("big.bin", new byte[2 * 1024 * 1024]));
        var github = PublishServer(asset: ServerRelease("1.583.0", bomb));

        var small = new ComponentDescriptor
        {
            Id = LanguageServer.Id,
            DisplayName = LanguageServer.DisplayName,
            Repository = LanguageServer.Repository,
            LicenseUrl = LanguageServer.LicenseUrl,
            ExecutableName = LanguageServer.ExecutableName,
            AssetNameFor = LanguageServer.AssetNameFor,
            MaxDownloadBytes = LanguageServer.MaxDownloadBytes,
            MaxExtractedBytes = 1024 * 1024
        };

        using var installer = _folder.Installer(github);
        var offer = await installer.ResolveLatestAsync(small);

        var failure = await Assert.ThrowsAsync<ComponentInstallException>(() => installer.InstallAsync(offer));

        Assert.Equal(ComponentInstallError.TooLarge, failure.Reason);
        Assert.Empty(_folder.Files());
    }

    [Fact]
    public async Task ABodyLongerThanTheReleaseDeclaredIsStopped()
    {
        var archive = TestArchives.Zip(TestArchives.Program());
        var github = PublishServer(asset: ServerRelease("1.583.0", archive));
        using var installer = _folder.Installer(github);
        var offer = await installer.ResolveLatestAsync(LanguageServer);

        // The storage host sends more than the release said the file holds.
        github.Override = uri => uri.Host == "release-assets.githubusercontent.com"
            ? FakeGitHub.Bytes([.. archive, .. new byte[1024]])
            : null;

        var failure = await Assert.ThrowsAsync<ComponentInstallException>(() => installer.InstallAsync(offer));

        Assert.Equal(ComponentInstallError.TooLarge, failure.Reason);
        Assert.Empty(_folder.Files());
    }

    [Fact]
    public async Task AReleaseLargerThanTheComponentMayBeIsNotOffered()
    {
        var github = PublishServer();
        using var installer = _folder.Installer(github);

        var tiny = new ComponentDescriptor
        {
            Id = LanguageServer.Id,
            DisplayName = LanguageServer.DisplayName,
            Repository = LanguageServer.Repository,
            LicenseUrl = LanguageServer.LicenseUrl,
            ExecutableName = LanguageServer.ExecutableName,
            AssetNameFor = LanguageServer.AssetNameFor,
            MaxDownloadBytes = 10,
            MaxExtractedBytes = 1024
        };

        var failure = await Assert.ThrowsAsync<ComponentInstallException>(() => installer.ResolveLatestAsync(tiny));

        Assert.Equal(ComponentInstallError.TooLarge, failure.Reason);
    }

    [Theory]
    [InlineData("https://evil.example.com/asset.zip")]
    [InlineData("http://release-assets.githubusercontent.com/asset.zip")]
    [InlineData("https://githubusercontent.com.evil.example/asset.zip")]
    public async Task ARedirectAwayFromGitHubIsRefused(string target)
    {
        var github = PublishServer();
        using var installer = _folder.Installer(github);
        var offer = await installer.ResolveLatestAsync(LanguageServer);

        github.Override = uri =>
        {
            if (uri.Host != "github.com") return null;

            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri(target);

            return redirect;
        };

        var failure = await Assert.ThrowsAsync<ComponentInstallException>(() => installer.InstallAsync(offer));

        Assert.Equal(ComponentInstallError.UnsafeRedirect, failure.Reason);
        Assert.DoesNotContain(github.Requests, uri => uri.ToString() == target);
        Assert.Empty(_folder.Files());
    }

    [Fact]
    public async Task ACancelledDownloadLeavesNothing()
    {
        var archive = TestArchives.Zip(TestArchives.Program(), new ArchiveFile("padding.bin", RandomBytes(256 * 1024)));
        var github = PublishServer(asset: ServerRelease("1.583.0", archive));
        using var installer = _folder.Installer(github);
        var offer = await installer.ResolveLatestAsync(LanguageServer);

        using var cancellation = new CancellationTokenSource();
        var firstChunkSent = new TaskCompletionSource();

        // Half of the body, then silence until the test cancels.
        github.Override = uri => uri.Host == "release-assets.githubusercontent.com"
            ? StalledAfterHalf(archive, firstChunkSent)
            : null;

        var install = installer.InstallAsync(offer, ct: cancellation.Token);

        await firstChunkSent.Task;
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => install);

        Assert.Null(installer.GetInstalled(LanguageServer));
        Assert.Empty(_folder.Files());
    }

    [Fact]
    public async Task AFailedUpdateKeepsTheWorkingVersion()
    {
        var github = PublishServer("1.0.0");
        using var installer = _folder.Installer(github);

        var first = await installer.InstallAsync(await installer.ResolveLatestAsync(LanguageServer));

        // The next release is published with a digest that does not match its file.
        var newer = TestArchives.Zip(TestArchives.Program(text: "#!/bin/sh\necho new\n"));
        github.Publish(
            LanguageServerRepository, "1.1.0", ServerRelease("1.1.0", newer, "sha256:" + new string('1', 64)));

        var update = await installer.CheckForUpdateAsync(LanguageServer);

        Assert.Equal("1.1.0", update!.Version);

        await Assert.ThrowsAsync<ComponentInstallException>(() => installer.InstallAsync(update));

        var stillInstalled = installer.GetInstalled(LanguageServer);

        Assert.Equal("1.0.0", stillInstalled!.Version);
        Assert.Equal(first.ExecutablePath, stillInstalled.ExecutablePath);
        Assert.True(File.Exists(stillInstalled.ExecutablePath));
        Assert.False(Directory.Exists(Path.Combine(_folder.Root, LanguageServer.Id, "1.1.0")));
    }

    [Fact]
    public async Task ASuccessfulUpdateMovesThePointerAndRemovesTheOldVersion()
    {
        var github = PublishServer("1.0.0");
        using var installer = _folder.Installer(github);

        await installer.InstallAsync(await installer.ResolveLatestAsync(LanguageServer));

        github.Publish(LanguageServerRepository, "1.1.0", ServerRelease("1.1.0"));

        var update = await installer.CheckForUpdateAsync(LanguageServer);
        var updated = await installer.InstallAsync(update!);

        Assert.Equal("1.1.0", installer.GetInstalled(LanguageServer)!.Version);
        Assert.True(File.Exists(updated.ExecutablePath));
        Assert.False(Directory.Exists(Path.Combine(_folder.Root, LanguageServer.Id, "1.0.0")));
    }

    [Fact]
    public async Task NoUpdateIsOfferedWhenTheInstalledVersionIsCurrent()
    {
        var github = PublishServer("1.0.0");
        using var installer = _folder.Installer(github);

        await installer.InstallAsync(await installer.ResolveLatestAsync(LanguageServer));

        Assert.Null(await installer.CheckForUpdateAsync(LanguageServer));
    }

    [Fact]
    public async Task NothingTouchesTheNetworkUntilAskedTo()
    {
        var github = PublishServer("1.0.0");

        using (var installer = _folder.Installer(github))
        {
            Assert.Null(installer.GetInstalled(LanguageServer));
        }

        Assert.Empty(github.Requests);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task UninstallRemovesEveryVersion()
    {
        var github = PublishServer("1.0.0");
        using var installer = _folder.Installer(github);

        await installer.InstallAsync(await installer.ResolveLatestAsync(LanguageServer));
        installer.Uninstall(LanguageServer);

        Assert.Null(installer.GetInstalled(LanguageServer));
        Assert.False(Directory.Exists(Path.Combine(_folder.Root, LanguageServer.Id)));
    }

    [Fact]
    public async Task APointerEditedToPointOutsideTheFolderIsNotFollowed()
    {
        var github = PublishServer("1.0.0");
        using var installer = _folder.Installer(github);

        await installer.InstallAsync(await installer.ResolveLatestAsync(LanguageServer));

        var pointer = Path.Combine(_folder.Root, LanguageServer.Id, "current.json");

        File.WriteAllText(pointer, """{"version":"1.0.0","executable":"../../../../bin/sh"}""");

        Assert.Null(installer.GetInstalled(LanguageServer));
    }

    [Fact]
    public async Task APrereleaseIsNeverOffered()
    {
        var github = new FakeGitHub();
        github.PublishPrerelease(LanguageServerRepository, "2.0.0-beta.1", ServerRelease("2.0.0-beta.1"));
        using var installer = _folder.Installer(github);

        var failure = await Assert.ThrowsAsync<ComponentInstallException>(
            () => installer.ResolveLatestAsync(LanguageServer));

        Assert.Equal(ComponentInstallError.NoRelease, failure.Reason);
    }

    [Theory]
    [InlineData("darwin", "arm64", false, "copilot-language-server-darwin-arm64-9.9.9.zip", "copilot-darwin-arm64.tar.gz")]
    [InlineData("darwin", "x64", false, "copilot-language-server-darwin-x64-9.9.9.zip", "copilot-darwin-x64.tar.gz")]
    [InlineData("linux", "x64", false, "copilot-language-server-linux-x64-9.9.9.zip", "copilot-linux-x64.tar.gz")]
    [InlineData("linux", "arm64", true, "copilot-language-server-linux-arm64-9.9.9.zip", "copilot-linuxmusl-arm64.tar.gz")]
    [InlineData("win32", "x64", false, "copilot-language-server-win32-x64-9.9.9.zip", "copilot-win32-x64.zip")]
    public void TheAssetIsChosenForTheMachine(
        string os, string architecture, bool musl, string expectedServer, string expectedCli)
    {
        var platform = new ComponentPlatform(os, architecture, musl);

        Assert.Equal(expectedServer, ComponentCatalog.CopilotLanguageServer.AssetNameFor(platform, "9.9.9"));
        Assert.Equal(expectedCli, ComponentCatalog.CopilotCli.AssetNameFor(platform, "9.9.9"));
    }

    [Fact]
    public async Task AMachineWithNoBuildIsToldSo()
    {
        var github = PublishServer();
        using var installer = _folder.Installer(github, new ComponentPlatform("linux", "unsupported"));

        var failure = await Assert.ThrowsAsync<ComponentInstallException>(
            () => installer.ResolveLatestAsync(LanguageServer));

        Assert.Equal(ComponentInstallError.NoAssetForPlatform, failure.Reason);
    }

    [Fact]
    public async Task NoDownloadHostOutsideGitHubIsEverContacted()
    {
        var github = PublishServer();
        using var installer = _folder.Installer(github);

        await installer.InstallAsync(await installer.ResolveLatestAsync(LanguageServer));

        Assert.All(github.Requests, uri => Assert.True(
            uri.Scheme == "https"
            && (uri.Host.EndsWith("github.com", StringComparison.Ordinal)
                || uri.Host.EndsWith("githubusercontent.com", StringComparison.Ordinal)),
            uri.ToString()));
    }

    private static byte[] RandomBytes(int count)
    {
        var bytes = new byte[count];

        // Incompressible, so the zipped archive is as large as the content and a half-body is a real half.
        new Random(7).NextBytes(bytes);

        return bytes;
    }

    private static HttpResponseMessage StalledAfterHalf(byte[] archive, TaskCompletionSource firstChunkSent)
    {
        var content = new StreamContent(new StallingStream(archive, archive.Length / 2, firstChunkSent));
        content.Headers.ContentLength = archive.Length;

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    /// <summary>Runs synchronously, so a test reads what was reported without waiting for a thread hop.</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    /// <summary>Gives the first part of the bytes, signals, and then never answers a read until cancelled.</summary>
    private sealed class StallingStream(byte[] bytes, int first, TaskCompletionSource firstChunkSent) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_position >= first)
            {
                firstChunkSent.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }

            var count = Math.Min(Math.Min(buffer.Length, first - _position), 32 * 1024);

            bytes.AsMemory(_position, count).CopyTo(buffer);
            _position += count;

            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
