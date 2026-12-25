using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Basalt.Core.Localization;
using Basalt.Workspace.Ai.Install;

namespace Basalt.Shell.Agents;

/// <summary>
/// Asks before a component is downloaded, then downloads it.
///
/// The dialog looks up the latest release when it opens (release metadata
/// only) and shows what would be fetched: the version, the address and the
/// host it is on, the size, the folder it goes into and where its licence can
/// be read. Not one byte of the program itself is requested until Install is
/// pressed. Cancel works at every stage and leaves nothing installed.
/// </summary>
internal sealed class ComponentInstallDialog : Window
{
    private readonly ComponentDescriptor _component;
    private readonly ComponentInstaller _installer;
    private readonly Func<Uri, Task> _openLink;
    private readonly StackPanel _details = new() { Spacing = 6, IsVisible = false };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar _progress = new() { IsVisible = false, Minimum = 0, Maximum = 1 };
    private readonly Button _install;
    private readonly Button _cancel;

    private InstallOffer? _offer;
    private CancellationTokenSource? _running;
    private bool _installing;

    /// <param name="component">What to install.</param>
    /// <param name="installer">Looks up and installs; tests give it a fake HTTP handler.</param>
    /// <param name="openLink">Opens the licence in the browser; the system launcher when null.</param>
    public ComponentInstallDialog(
        ComponentDescriptor component, ComponentInstaller installer, Func<Uri, Task>? openLink = null)
    {
        _component = component;
        _installer = installer;
        _openLink = openLink ?? OpenWithLauncherAsync;

        Title = Localizer.Get(StringKeys.ComponentInstallTitle, component.DisplayName);
        Width = 560;
        MinWidth = 440;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _install = new Button
        {
            Content = Localizer.Get(StringKeys.ComponentInstall),
            IsDefault = true,
            IsEnabled = false,
            Classes = { "primary" }
        };

        _cancel = new Button { Content = Localizer.Get(StringKeys.ButtonCancel), IsCancel = true };

        AutomationProperties.SetName(_install, Localizer.Get(StringKeys.ComponentInstall));
        AutomationProperties.SetName(_cancel, Localizer.Get(StringKeys.ButtonCancel));
        AutomationProperties.SetName(_progress, Localizer.Get(StringKeys.ComponentProgressName));
        AutomationProperties.SetName(_status, Localizer.Get(StringKeys.ComponentChecking));

        _install.Click += (_, _) => Guarded.Run(InstallAsync, ShowFailure, "install");
        _cancel.Click += (_, _) => CancelOrClose();

        Content = new DockPanel
        {
            Margin = new Thickness(20),
            Children = { Footer(), Body() }
        };

        Opened += (_, _) => Guarded.Run(LookUpAsync, ShowFailure, "install");
        Closing += (_, _) => _running?.Cancel();
    }

    /// <summary>What the user is being offered; null until the lookup has answered.</summary>
    internal InstallOffer? Offer => _offer;

    /// <summary>The installed component once the dialog has finished, otherwise null.</summary>
    public InstalledComponent? Installed { get; private set; }

    /// <summary>The message under the details: progress, outcome or the reason for a failure.</summary>
    internal string StatusText => _status.Text ?? "";

    internal Button InstallButton => _install;

    internal Button CancelButton => _cancel;

    /// <summary>Shows the dialog over <paramref name="owner"/>; returns the installed component, or null.</summary>
    public static async Task<InstalledComponent?> ShowAsync(
        Window owner, ComponentDescriptor component, ComponentInstaller installer)
    {
        var dialog = new ComponentInstallDialog(component, installer);

        await dialog.ShowDialog(owner);

        return dialog.Installed;
    }

    private Control Body()
    {
        _status.Text = Localizer.Get(StringKeys.ComponentChecking);

        var intro = new TextBlock
        {
            Text = Localizer.Get(StringKeys.ComponentIntro, _component.DisplayName),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };

        _progress.Margin = new Thickness(0, 12, 0, 0);
        _status.Margin = new Thickness(0, 8, 0, 0);

        return new StackPanel { Children = { intro, _details, _progress, _status } };
    }

    private Control Footer()
    {
        var footer = new Border
        {
            Padding = new Thickness(0, 16, 0, 0),
            Child = DialogButtons.Row(_install, _cancel)
        };

        DockPanel.SetDock(footer, Avalonia.Controls.Dock.Bottom);

        return footer;
    }

    private async Task LookUpAsync()
    {
        _running = new CancellationTokenSource();

        try
        {
            _offer = await _installer.ResolveLatestAsync(_component, _running.Token);
        }
        catch (ComponentInstallException ex)
        {
            ShowFailure(Describe(ex));
            return;
        }

        FillDetails(_offer);

        _status.Text = "";
        _install.IsEnabled = true;
        _install.Focus();
    }

    private void FillDetails(InstallOffer offer)
    {
        _details.Children.Clear();

        AddRow(StringKeys.ComponentLabelComponent, offer.Component.DisplayName);
        AddRow(StringKeys.ComponentLabelVersion, offer.Version);
        AddRow(StringKeys.ComponentLabelSource, offer.SourceHost);
        AddRow(StringKeys.ComponentLabelAddress, offer.SourceUrl.ToString());
        AddRow(StringKeys.ComponentLabelSize, Localizer.Get(StringKeys.ComponentSizeMegabytes, offer.SizeBytes / 1048576.0));
        AddRow(StringKeys.ComponentLabelFolder, offer.InstallFolder);

        var license = new Button
        {
            Content = Localizer.Get(StringKeys.ComponentReadLicense),
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(0)
        };

        license.Click += (_, _) => Guarded.Run(() => _openLink(offer.LicenseUrl), ShowFailure, "install");

        AutomationProperties.SetName(license, Localizer.Get(StringKeys.ComponentLabelLicense));

        _details.Children.Add(Row(StringKeys.ComponentLabelLicense, license));
        _details.IsVisible = true;
    }

    private void AddRow(string labelKey, string value)
    {
        var text = new SelectableTextBlock { Text = value, TextWrapping = TextWrapping.Wrap };

        AutomationProperties.SetName(text, Localizer.Get(labelKey));

        _details.Children.Add(Row(labelKey, text));
    }

    private static Control Row(string labelKey, Control value)
    {
        var label = new TextBlock
        {
            Text = Localizer.Get(labelKey),
            Opacity = 0.65,
            Width = 120,
            VerticalAlignment = VerticalAlignment.Top
        };

        var row = new DockPanel { LastChildFill = true };

        DockPanel.SetDock(label, Avalonia.Controls.Dock.Left);
        row.Children.Add(label);
        row.Children.Add(value);

        return row;
    }

    private async Task InstallAsync()
    {
        if (_offer is not { } offer || _installing) return;

        _installing = true;
        _install.IsEnabled = false;
        _progress.IsVisible = true;
        _progress.Value = 0;
        _status.Foreground = null;

        _running = new CancellationTokenSource();

        var progress = new Progress<InstallProgress>(ShowProgress);

        try
        {
            Installed = await _installer.InstallAsync(offer, progress, _running.Token);
        }
        catch (OperationCanceledException)
        {
            _status.Text = Localizer.Get(StringKeys.ComponentCancelled);
            _progress.IsVisible = false;
            _install.IsEnabled = true;
            return;
        }
        catch (ComponentInstallException ex)
        {
            _progress.IsVisible = false;
            _install.Content = Localizer.Get(StringKeys.ComponentTryAgain);
            _install.IsEnabled = true;

            ShowFailure(Describe(ex));
            return;
        }
        finally
        {
            _installing = false;
        }

        _status.Text = Localizer.Get(StringKeys.ComponentInstalled, offer.Component.DisplayName, offer.Version);
        Close();
    }

    private void ShowProgress(InstallProgress progress)
    {
        _status.Text = progress.Phase switch
        {
            InstallPhase.Downloading => Localizer.Get(
                StringKeys.ComponentDownloading, Megabytes(progress.BytesDone), Megabytes(progress.TotalBytes)),
            InstallPhase.Verifying => Localizer.Get(StringKeys.ComponentVerifying),
            InstallPhase.Extracting => Localizer.Get(StringKeys.ComponentExtracting),
            _ => Localizer.Get(StringKeys.ComponentFinishing)
        };

        _progress.IsIndeterminate = progress.Phase != InstallPhase.Downloading;

        if (progress.Phase == InstallPhase.Downloading && progress.TotalBytes > 0)
            _progress.Value = (double)progress.BytesDone / progress.TotalBytes;
    }

    private static string Megabytes(long bytes) =>
        Localizer.Get(StringKeys.ComponentSizeMegabytes, bytes / 1048576.0);

    private void CancelOrClose()
    {
        if (_installing)
        {
            _status.Text = Localizer.Get(StringKeys.ComponentCancelling);
            _running?.Cancel();
            return;
        }

        Close();
    }

    private void ShowFailure(string message)
    {
        _status.Text = message;
        _status.Foreground = Brushes.OrangeRed;
    }

    /// <summary>The failure in the user's language; the English detail is kept for the specifics (host, file).</summary>
    internal static string Describe(ComponentInstallException ex) => ex.Reason switch
    {
        ComponentInstallError.Network => Localizer.Get(StringKeys.ComponentErrorNetwork, ex.Detail),
        ComponentInstallError.NoRelease => Localizer.Get(StringKeys.ComponentErrorNoRelease, ex.Detail),
        ComponentInstallError.NoAssetForPlatform => Localizer.Get(StringKeys.ComponentErrorNoAsset, ex.Detail),
        ComponentInstallError.NoChecksum => Localizer.Get(StringKeys.ComponentErrorNoChecksum),
        ComponentInstallError.ChecksumMismatch => Localizer.Get(StringKeys.ComponentErrorChecksumMismatch),
        ComponentInstallError.TooLarge => Localizer.Get(StringKeys.ComponentErrorTooLarge),
        ComponentInstallError.UnsafeRedirect => Localizer.Get(StringKeys.ComponentErrorUnsafeRedirect, ex.Detail),
        ComponentInstallError.UnsafeArchive => Localizer.Get(StringKeys.ComponentErrorUnsafeArchive, ex.Detail),
        ComponentInstallError.ArchiveInvalid => Localizer.Get(StringKeys.ComponentErrorArchiveInvalid, ex.Detail),
        ComponentInstallError.ExecutableMissing => Localizer.Get(StringKeys.ComponentErrorExecutableMissing, ex.Detail),
        _ => Localizer.Get(StringKeys.ComponentErrorIo, ex.Detail)
    };

    private async Task OpenWithLauncherAsync(Uri uri)
    {
        if (GetTopLevel(this)?.Launcher is { } launcher) await launcher.LaunchUriAsync(uri);
    }
}
