using System.Net.Sockets;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Basalt.Core.Localization;
using Basalt.Shell;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;

namespace Basalt.Tests;

/// <summary>
/// The whole path in a real window: the menu starts the agent in a terminal,
/// the agent reaches the IDE with what it was given, and the user's click on
/// its card writes the file. The agent is a shell script in Claude Code's
/// place, so no account and no model is involved.
/// </summary>
public sealed class AgentWindowTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-agent-window-").FullName;
    private readonly string? _previousPath = Environment.GetEnvironmentVariable("PATH");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("PATH", _previousPath);

        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [AvaloniaFact]
    public async Task An_agent_started_from_the_menu_proposes_an_edit_the_user_accepts()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The stand-in agent is a shell script.");

        var project = Path.Combine(_root, "App.vbproj");
        File.WriteAllText(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);

        var source = Path.Combine(_root, "Program.vb");
        File.WriteAllText(source, "Module Before\nEnd Module\n");
        InstallStandIn();

        using var host = new TestWindow(project);
        await host.SettleAsync(10);
        var viewModel = (MainWindowViewModel)host.Window.DataContext!;
        await PumpUntilAsync(() => viewModel.SolutionPath is not null && !viewModel.IsBusy);

        host.Window.MenuEntriesForTests()
            .Single(menu => menu.Header == Localizer.Get(StringKeys.MenuTools)).Children!
            .Single(entry => entry.Header == Localizer.Get(StringKeys.MenuToolsClaudeCode)).Action!();

        Button? AcceptButton() => host.Window.GetVisualDescendants()
            .OfType<AiChangeSetCard>()
            .SelectMany(card => card.Buttons)
            .FirstOrDefault(button => button.Name == "Accept");

        await PumpUntilAsync(() => AcceptButton() is not null);
        Assert.Equal("Module Before\nEnd Module\n", File.ReadAllText(source));

        var accept = AcceptButton();
        Assert.True(accept is not null, string.Join('\n', viewModel.BuildOutput));
        accept.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        await PumpUntilAsync(() => File.ReadAllText(source).Contains("After"));
        Assert.Equal("Module After\nEnd Module\n", File.ReadAllText(source));

        var address = new Uri(File.ReadAllText(Path.Combine(_root, "address")));

        // Stop ends what is being debugged, run or tested, not the agents.
        await (Task)typeof(MainWindow)
            .GetMethod("StopEverythingAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(host.Window, null)!;
        await Task.Delay(500);
        Assert.True(IsListening(address));

        host.Dispose();
        await PumpUntilAsync(() => !IsListening(address));
        Assert.False(IsListening(address));
    }

    private static bool IsListening(Uri address)
    {
        try
        {
            using var client = new TcpClient(address.Host, address.Port);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>Takes the address from the command line and the token from the environment, as the real one does.</summary>
    private void InstallStandIn()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "tools")).FullName;
        var program = Path.Combine(folder, "claude");

        File.WriteAllText(program, """
            #!/bin/sh
            url=$(printf '%s' "$*" | sed -n 's/.*"url":"\([^"]*\)".*/\1/p')
            printf '%s' "$url" > address
            curl -s -X POST "$url" \
              -H "Authorization: Bearer $BASALT_AGENT_TOKEN" -H 'Content-Type: application/json' \
              -d '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"apply_edits","arguments":{"edits":[{"path":"Program.vb","old_text":"Before","new_text":"After"}]}}}'

            """.ReplaceLineEndings("\n"));

#pragma warning disable CA1416 // The test is skipped on Windows.
        File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
#pragma warning restore CA1416

        Environment.SetEnvironmentVariable("PATH", folder + Path.PathSeparator + _previousPath);
    }

    private static async Task PumpUntilAsync(Func<bool> isDone)
    {
        for (var attempt = 0; attempt < 600 && !isDone(); attempt++)
        {
            await Task.Delay(30);
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
        }
    }
}
