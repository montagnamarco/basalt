using System.Net;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Basalt.Core.Localization;
using Basalt.Shell.Agents;
using Basalt.Workspace.Ai.Install;

namespace Basalt.Tests;

/// <summary>
/// The dialog that asks before a component is downloaded: what it shows, that
/// nothing is fetched until the user agrees, and what it says when it fails.
/// </summary>
public sealed class ComponentInstallDialogTests : IDisposable
{
    private const string Repository = "github/copilot-language-server-release";

    private static readonly ComponentDescriptor Component = ComponentCatalog.CopilotLanguageServer;

    private readonly ComponentFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private static string L(string key) => Localizer.Get(key);

    private static FakeGitHub Github(string? digest = "", byte[]? archive = null)
    {
        archive ??= TestArchives.Zip(TestArchives.Program());

        var github = new FakeGitHub();

        github.Publish(
            Repository,
            "1.583.0",
            new FakeAsset(
                "copilot-language-server-darwin-arm64-1.583.0.zip", archive,
                digest == "" ? FakeGitHub.DigestOf(archive) : digest));

        return github;
    }

    private (ComponentInstallDialog Dialog, ComponentInstaller Installer) Open(
        FakeGitHub github, Func<Uri, Task>? openLink = null)
    {
        var installer = _folder.Installer(github);
        var dialog = new ComponentInstallDialog(Component, installer, openLink);

        dialog.Show();

        return (dialog, installer);
    }

    private static async Task PumpUntilAsync(Func<bool> isDone)
    {
        for (var attempt = 0; attempt < 300 && !isDone(); attempt++)
        {
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
        }

        Assert.True(isDone(), "The condition was never met.");
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static List<string> Texts(Window dialog) =>
        dialog.GetVisualDescendants()
            .OfType<TextBlock>()
            .Select(text => text.Text ?? "")
            .Where(text => text.Length > 0)
            .ToList();

    [AvaloniaFact]
    public async Task ItShowsWhatWillBeFetchedAndFetchesNothingYet()
    {
        var github = Github();
        var (dialog, installer) = Open(github);
        using var _ = installer;

        await PumpUntilAsync(() => dialog.Offer is not null);
        dialog.UpdateLayout();

        var texts = Texts(dialog);

        Assert.Contains(L(StringKeys.ComponentLabelVersion), texts);
        Assert.Contains("1.583.0", texts);
        Assert.Contains("github.com", texts);
        Assert.Contains(dialog.Offer!.SourceUrl.ToString(), texts);
        Assert.Contains(dialog.Offer.InstallFolder, texts);
        Assert.Contains(Localizer.Get(StringKeys.ComponentSizeMegabytes, dialog.Offer.SizeBytes / 1048576.0), texts);

        Assert.True(dialog.InstallButton.IsEnabled);
        Assert.Empty(github.AssetRequests);
        Assert.Empty(_folder.Files());

        dialog.Close();
    }

    [AvaloniaFact]
    public async Task EveryControlThatMattersHasAnAutomationName()
    {
        var (dialog, installer) = Open(Github());
        using var _ = installer;

        await PumpUntilAsync(() => dialog.Offer is not null);
        dialog.UpdateLayout();

        Assert.Equal(L(StringKeys.ComponentInstall), AutomationProperties.GetName(dialog.InstallButton));
        Assert.Equal(L(StringKeys.ButtonCancel), AutomationProperties.GetName(dialog.CancelButton));

        var link = dialog.GetVisualDescendants().OfType<Button>()
            .Single(button => button.Content as string == L(StringKeys.ComponentReadLicense));

        Assert.Equal(L(StringKeys.ComponentLabelLicense), AutomationProperties.GetName(link));

        var bar = dialog.GetVisualDescendants().OfType<ProgressBar>().Single();

        Assert.Equal(L(StringKeys.ComponentProgressName), AutomationProperties.GetName(bar));

        dialog.Close();
    }

    [AvaloniaFact]
    public async Task TheLicenceLinkOpensThroughTheInjectedOpener()
    {
        var opened = new List<Uri>();
        var (dialog, installer) = Open(Github(), uri =>
        {
            opened.Add(uri);
            return Task.CompletedTask;
        });

        using var _ = installer;

        await PumpUntilAsync(() => dialog.Offer is not null);
        dialog.UpdateLayout();

        var link = dialog.GetVisualDescendants().OfType<Button>()
            .Single(button => button.Content as string == L(StringKeys.ComponentReadLicense));

        Click(link);

        await PumpUntilAsync(() => opened.Count == 1);

        Assert.Equal(Component.LicenseUrl, opened[0]);

        dialog.Close();
    }

    [AvaloniaFact]
    public async Task CancellingBeforeInstallingFetchesAndWritesNothing()
    {
        var github = Github();
        var (dialog, installer) = Open(github);
        using var _ = installer;

        await PumpUntilAsync(() => dialog.Offer is not null);

        Click(dialog.CancelButton);
        Dispatcher.UIThread.RunJobs();

        Assert.False(dialog.IsVisible);
        Assert.Null(dialog.Installed);
        Assert.Empty(github.AssetRequests);
        Assert.Empty(_folder.Files());
    }

    [AvaloniaFact]
    public async Task InstallingDownloadsVerifiesAndClosesWithTheInstalledComponent()
    {
        var github = Github();
        var (dialog, installer) = Open(github);
        using var _ = installer;

        await PumpUntilAsync(() => dialog.Offer is not null);

        Click(dialog.InstallButton);

        await PumpUntilAsync(() => dialog.Installed is not null);

        Assert.True(File.Exists(dialog.Installed!.ExecutablePath));
        Assert.Equal(dialog.Installed, installer.GetInstalled(Component));
        Assert.NotEmpty(github.AssetRequests);

        await PumpUntilAsync(() => !dialog.IsVisible);
    }

    [AvaloniaFact]
    public async Task ABadChecksumIsSaidClearlyAndNothingIsInstalled()
    {
        var github = Github(digest: "sha256:" + new string('0', 64));
        var (dialog, installer) = Open(github);
        using var _ = installer;

        await PumpUntilAsync(() => dialog.Offer is not null);

        Click(dialog.InstallButton);

        await PumpUntilAsync(() => dialog.StatusText == L(StringKeys.ComponentErrorChecksumMismatch));

        Assert.True(dialog.IsVisible);
        Assert.Equal(L(StringKeys.ComponentTryAgain), dialog.InstallButton.Content);
        Assert.True(dialog.InstallButton.IsEnabled);
        Assert.Null(dialog.Installed);
        Assert.Empty(_folder.Files());

        dialog.Close();
    }

    [AvaloniaFact]
    public async Task AReleaseWithNoChecksumIsExplainedAndCannotBeInstalled()
    {
        var github = Github(digest: null);
        var (dialog, installer) = Open(github);
        using var _ = installer;

        await PumpUntilAsync(() => dialog.StatusText == L(StringKeys.ComponentErrorNoChecksum));

        Assert.False(dialog.InstallButton.IsEnabled);
        Assert.Null(dialog.Offer);
        Assert.Empty(github.AssetRequests);

        dialog.Close();
    }

    [AvaloniaFact]
    public async Task AnUnreachableGitHubIsExplained()
    {
        var github = Github();

        github.Override = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

        var (dialog, installer) = Open(github);
        using var _ = installer;

        await PumpUntilAsync(() => dialog.StatusText.Contains("503", StringComparison.Ordinal));

        Assert.Equal(Localizer.Get(StringKeys.ComponentErrorNetwork, "HTTP 503 from api.github.com"), dialog.StatusText);
        Assert.False(dialog.InstallButton.IsEnabled);

        dialog.Close();
    }

    [AvaloniaFact]
    public async Task CancellingDuringTheDownloadStopsItAndLeavesNothing()
    {
        var archive = TestArchives.Zip(TestArchives.Program(), new ArchiveFile("padding.bin", new byte[64 * 1024]));
        var github = Github(archive: archive);
        var started = new TaskCompletionSource();

        // The storage host answers, then never sends the body.
        github.Override = uri =>
        {
            if (uri.Host != "release-assets.githubusercontent.com") return null;

            started.TrySetResult();

            var content = new StreamContent(new HangingStream());
            content.Headers.ContentLength = archive.Length;

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        };

        var (dialog, installer) = Open(github);
        using var _ = installer;

        await PumpUntilAsync(() => dialog.Offer is not null);

        Click(dialog.InstallButton);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Click(dialog.CancelButton);

        await PumpUntilAsync(() => dialog.StatusText == L(StringKeys.ComponentCancelled));

        Assert.True(dialog.IsVisible);
        Assert.Null(dialog.Installed);
        Assert.Empty(_folder.Files());

        dialog.Close();
    }

    /// <summary>A body that never delivers a byte until it is cancelled.</summary>
    private sealed class HangingStream : Stream
    {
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
            await Task.Delay(Timeout.Infinite, ct);

            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
