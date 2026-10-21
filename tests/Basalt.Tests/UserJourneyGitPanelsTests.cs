using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Basalt.Core.Localization;
using Basalt.Core.Services;
using Basalt.Shell;
using Basalt.Shell.Controls;
using Basalt.Shell.Git;
using Basalt.Shell.ViewModels;
using Basalt.Workspace.SourceControl;

namespace Basalt.Tests;

/// <summary>
/// The Git panels - Git Changes, Branches and the diff view - driven the way a
/// person would through a real <see cref="MainWindow"/>: a solution opened in a
/// real repository made with <c>git init</c> in a temp folder, files edited and
/// saved in the editor, rows double-tapped, buttons pressed, menus chosen. The
/// outcome is checked against what git itself reports and against what the
/// panels and the status bar show.
///
/// Each test is one journey. Where a journey turned out to be broken, the fix
/// lives next to the code it changed and the journey here is its regression
/// test. None of these tests call a real AI provider or a remote.
/// </summary>
public sealed class UserJourneyGitPanelsTests : IDisposable
{
    private const string OriginalProgram =
        "Module Program\n    Sub Main()\n    End Sub\nEnd Module\n";

    private const string EditedProgram =
        "Module Launcher\n    Sub Main()\n        Console.WriteLine(\"Hi\")\n    End Sub\nEnd Module\n";

    private readonly string _root =
        Directory.CreateTempSubdirectory("basalt-git-panels-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ------------------------------------------------------------------
    // Repository helpers. Every git call runs in the temp repository with
    // only its own settings: a machine's global identity, signing key or
    // hooks path must never decide what a journey does.
    // ------------------------------------------------------------------

    /// <summary>Runs git in the temp repository and returns what it printed; throws on failure.</summary>
    private string Git(params string[] arguments)
    {
        var info = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(_root, ".no-global-gitconfig");
        foreach (var argument in arguments) info.ArgumentList.Add(argument);

        using var process = System.Diagnostics.Process.Start(info)!;

        // Output is read to its end before the exit code is asked for; the
        // error text is only read on failure, so it is never what git waits on.
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"git {string.Join(' ', arguments)} failed: {process.StandardError.ReadToEnd()}");

        return output;
    }

    /// <summary>
    /// A repository with a local identity, commit signing off and a .gitignore
    /// that keeps build output out of Git Changes. Nothing is committed yet.
    /// </summary>
    private void InitRepository()
    {
        Git("init", "-q");
        Git("config", "user.email", "test@example.com");
        Git("config", "user.name", "Basalt-Test");
        Git("config", "commit.gpgsign", "false");

        // Without it, opening the project makes Roslyn write obj/ and that shows up as an
        // untracked change no journey here is about.
        File.WriteAllText(Path.Combine(_root, ".gitignore"), "bin/\nobj/\n");
    }

    /// <summary>A console project with Program.vb in <paramref name="folder"/>; returns the project file.</summary>
    private static string CreateSolution(string folder)
    {
        Directory.CreateDirectory(folder);

        var project = Path.Combine(folder, "App.vbproj");
        File.WriteAllText(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <MyType>Empty</MyType>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(folder, "Program.vb"), OriginalProgram);

        return project;
    }

    /// <summary>A repository whose one commit holds a console project at its root.</summary>
    private string MakeRepoWithConsoleProject()
    {
        InitRepository();
        var project = CreateSolution(_root);

        Git("add", "-A");
        Git("commit", "-q", "-m", "Initial-commit");

        return project;
    }

    private string ProgramPath => Path.Combine(_root, "Program.vb");

    // ------------------------------------------------------------------
    // Window helpers: the way a person reaches the panels and drives them.
    // ------------------------------------------------------------------

    private static string L(string key) => Localizer.Get(key);

    /// <summary>Chooses a menu entry by its path of localized headers, the way a person does.</summary>
    private static void InvokeMenu(MainWindow window, params string[] path)
    {
        IReadOnlyList<MenuEntry> level = window.MenuEntriesForTests();
        MenuEntry? hit = null;

        foreach (var header in path)
        {
            hit = level.FirstOrDefault(e => e.Header == header)
                ?? throw new InvalidOperationException("menu entry not found: " + string.Join(" > ", path));
            level = hit.Children ?? [];
        }

        if (hit!.Action is { } action) action();
        else hit.Command!.Execute(null);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        for (var attempt = 0; attempt < 200 && !condition(); attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }

        Assert.True(condition(), because);
    }

    /// <summary>
    /// Opens the solution's repository the way the window does at start-up,
    /// and waits until the view model has found it.
    /// </summary>
    private static async Task<MainWindowViewModel> OpenedRepositoryAsync(TestWindow host)
    {
        await host.SettleAsync(10);

        var vm = (MainWindowViewModel)host.Window.DataContext!;
        await WaitUntilAsync(() => vm.Repository is not null, "the solution's repository was not detected");

        return vm;
    }

    /// <summary>Shows Git Changes through the Git menu, as a person reaches it.</summary>
    private static async Task<GitChangesPanel> ShowGitChangesAsync(TestWindow host)
    {
        InvokeMenu(host.Window, L(StringKeys.MenuGit), L(StringKeys.MenuGitCommit));
        await host.SettleAsync(5);

        return host.Window.GitChangesForTests!;
    }

    /// <summary>Shows the Branches panel through the Git menu.</summary>
    private static async Task<BranchPanel> ShowBranchesAsync(TestWindow host)
    {
        InvokeMenu(host.Window, L(StringKeys.MenuGit), L(StringKeys.MenuGitBranches));
        await host.SettleAsync(5);

        return host.Window.BranchesForTests!;
    }

    /// <summary>
    /// Opens a file in the editor, types new text into it and saves it with
    /// Save All, which is what a person does after editing.
    /// </summary>
    private static async Task EditAndSaveAsync(
        TestWindow host, MainWindowViewModel vm, string path, string newText)
    {
        await vm.OpenFileAsync(path);
        await host.SettleAsync(5);

        vm.ActiveDocument!.Text = newText;
        await host.SettleAsync(3);

        await vm.SaveAllAsync();
    }

    /// <summary>
    /// The two lists of Git Changes in the order they are laid out: the staged
    /// list above the unstaged one.
    /// </summary>
    private static (ListBox Staged, ListBox Unstaged) ChangeListsOf(GitChangesPanel panel)
    {
        var lists = panel.GetVisualDescendants().OfType<ListBox>().ToList();
        Assert.True(lists.Count >= 2, $"found {lists.Count} list boxes");

        return (lists[0], lists[1]);
    }

    /// <summary>The two lists of the Branches panel: local branches above remote ones.</summary>
    private static ListBox LocalListOf(BranchPanel panel) =>
        panel.GetVisualDescendants().OfType<ListBox>().First();

    /// <summary>
    /// What a person does to move a row across: select it, then double-tap it.
    /// Staging and checkout are both double-taps in the panels.
    /// </summary>
    private static void DoubleTap(ListBox list, object row)
    {
        list.SelectedItem = row;
        list.RaiseEvent(new TappedEventArgs(Control.DoubleTappedEvent, null!));
    }

    private static void PressButton(Visual root, string label) => ClickButton(
        root, button => Equals(button.Content, label));

    private static void ClickButton(Visual root, Func<Button, bool> choose)
    {
        var button = root.GetVisualDescendants().OfType<Button>().First(choose);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    /// <summary>Whatever dialog <see cref="MainWindow"/> opened on top of the window, if any.</summary>
    private static async Task<Window?> WaitForDialogAsync(TestWindow host)
    {
        Window? dialog = null;

        for (var attempt = 0; attempt < 60 && dialog is null; attempt++)
        {
            await host.SettleAsync(1);
            dialog = host.Window.OwnedWindows.FirstOrDefault();
        }

        return dialog;
    }

    /// <summary>Whether a panel shows a piece of text anywhere in its visual tree.</summary>
    private static bool Shows(Visual root, string text) =>
        root.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text);

    /// <summary>
    /// The branch name the status bar shows: its button's last text, after the
    /// branch glyph.
    /// </summary>
    private static string? StatusBarBranch(TestWindow host)
    {
        var button = host.Window.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Name == "BranchButton");

        return button?.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).LastOrDefault();
    }

    // ------------------------------------------------------------------
    // Journey 1: a changed file is listed in Git Changes as modified, and
    // opening its diff shows the removed and the added lines.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task EditingAFileListsItInGitChangesAndItsDiffShowsTheChangedLines()
    {
        var project = MakeRepoWithConsoleProject();

        using var host = new TestWindow(project);
        var vm = await OpenedRepositoryAsync(host);
        var changes = await ShowGitChangesAsync(host);

        await EditAndSaveAsync(host, vm, ProgramPath, EditedProgram);

        await WaitUntilAsync(() => changes.Unstaged.Any(r => r.Change.Path == "Program.vb"),
            "the saved file was not listed under Git Changes");

        var row = changes.Unstaged.Single(r => r.Change.Path == "Program.vb");
        Assert.Equal("M", row.Marker);
        Assert.Equal("Program.vb", row.Name);
        Assert.Equal("", row.Folder);

        // Clicking the row is how a person opens its diff, as a tab.
        GitDiffTabTesting.Click(ChangeListsOf(changes).Unstaged, row);

        await WaitUntilAsync(() => GitDiffTabTesting.TabFor(host.Window, row)?.View.Lines.Count > 0,
            "clicking the file did not open a tab with its diff");
        await host.SettleAsync(3);

        var tab = GitDiffTabTesting.TabFor(host.Window, row)!;
        var diff = tab.View;

        var removed = diff.Lines.Single(l => l.Kind == DiffLineKind.Removed && l.Text == "-Module Program");
        Assert.Equal(1, removed.OldLine);

        Assert.Contains(diff.Lines, l => l.Kind == DiffLineKind.Added && l.Text == "+Module Launcher");
        Assert.Contains(diff.Lines,
            l => l.Kind == DiffLineKind.Added && l.Text == "+        Console.WriteLine(\"Hi\")");
        Assert.Contains(diff.Lines, l => l.Kind == DiffLineKind.Context && l.Text.Contains("Sub Main()"));
        Assert.Contains(diff.Lines, l => l.Kind == DiffLineKind.Header && l.Text.StartsWith("@@", StringComparison.Ordinal));

        Assert.True(diff.IsEffectivelyVisible, "the diff tab was not brought to the front");
    }

    // ------------------------------------------------------------------
    // Journey 2: staging moves a file into the staged list, unstaging moves
    // it back, Commit stays off until something is staged and a message is
    // typed, and committing records exactly the staged file with the message.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task StagingUnstagingAndCommittingWithAMessageRecordsExactlyTheStagedFile()
    {
        var project = MakeRepoWithConsoleProject();

        using var host = new TestWindow(project);
        var vm = await OpenedRepositoryAsync(host);
        var changes = await ShowGitChangesAsync(host);

        await EditAndSaveAsync(host, vm, ProgramPath, EditedProgram);
        await WaitUntilAsync(() => changes.Unstaged.Any(r => r.Change.Path == "Program.vb"),
            "the saved file was not listed under Git Changes");

        // Nothing staged and no message: Commit is not offered.
        Assert.False(changes.CanCommit);

        var (stagedList, unstagedList) = ChangeListsOf(changes);

        DoubleTap(unstagedList, changes.Unstaged.Single(r => r.Change.Path == "Program.vb"));
        await WaitUntilAsync(() => changes.Staged.Any(r => r.Change.Path == "Program.vb"),
            "double-tapping an unstaged file did not stage it");
        Assert.Equal("Program.vb", Git("diff", "--cached", "--name-only").Trim());

        TypeCommitMessage(changes, "Rename the entry point");
        await host.SettleAsync(2);
        Assert.True(changes.CanCommit);

        // Unstaging: the file goes back to Changes and nothing is left in the index.
        DoubleTap(stagedList, changes.Staged.Single(r => r.Change.Path == "Program.vb"));
        await WaitUntilAsync(() => changes.Unstaged.Any(r => r.Change.Path == "Program.vb"),
            "double-tapping a staged file did not unstage it");
        Assert.Equal("", Git("diff", "--cached", "--name-only").Trim());

        // The message survives, but with nothing staged the commit is refused in the panel.
        Assert.Equal("Rename the entry point", changes.CommitMessage);
        Assert.False(changes.CanCommit);

        DoubleTap(unstagedList, changes.Unstaged.Single(r => r.Change.Path == "Program.vb"));
        await WaitUntilAsync(() => changes.Staged.Any(r => r.Change.Path == "Program.vb"),
            "the file could not be staged again");
        await host.SettleAsync(2);
        Assert.True(changes.CanCommit);

        // Commit with the panel's own button.
        PressButton(changes, L(StringKeys.GitCommit));

        await WaitUntilAsync(() => changes.IsShowingEmptyState,
            "the panel still lists changes after the commit");

        Assert.Equal("Rename the entry point", Git("log", "-1", "--format=%s").Trim());
        Assert.Equal("Basalt-Test", Git("log", "-1", "--format=%an").Trim());
        Assert.Equal("Program.vb", Git("show", "--name-only", "--format=", "HEAD").Trim());
        Assert.Equal("", Git("status", "--porcelain=v1").Trim());
        Assert.Equal("", changes.CommitMessage);
    }

    /// <summary>Types into the commit message box, which is the first text box of the panel.</summary>
    private static void TypeCommitMessage(GitChangesPanel changes, string message) =>
        changes.GetVisualDescendants().OfType<TextBox>().First().Text = message;

    // ------------------------------------------------------------------
    // Journey 3: create a branch from the Branches panel, switch to it and
    // back. The branch name in Git Changes, in the status bar and marked in the
    // branch list follows each switch.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task CreatingAndSwitchingBranchesMovesTheBranchNameInThePanelsAndTheStatusBar()
    {
        var project = MakeRepoWithConsoleProject();
        var main = Git("branch", "--show-current").Trim();

        using var host = new TestWindow(project);
        var vm = await OpenedRepositoryAsync(host);

        var changes = await ShowGitChangesAsync(host);
        await WaitUntilAsync(() => Shows(changes, main), "Git Changes does not name the current branch");
        Assert.Equal(main, StatusBarBranch(host));

        var branches = await ShowBranchesAsync(host);
        await WaitUntilAsync(() => branches.Local.Any(r => r.Branch.Name == main),
            "the Branches panel did not list the current branch");
        await WaitUntilAsync(() => Shows(branches, "● " + main),
            "the Branches panel does not mark the current branch");

        // Type a name and press Create: the new branch is checked out at once.
        branches.GetVisualDescendants().OfType<TextBox>().Single().Text = "feature";
        PressButton(branches, L(StringKeys.BranchCreate));

        await WaitUntilAsync(() => Git("branch", "--show-current").Trim() == "feature",
            "creating the branch did not switch to it");
        await WaitUntilAsync(() => Shows(changes, "feature"), "Git Changes still names the old branch");
        await WaitUntilAsync(() => StatusBarBranch(host) == "feature", "the status bar still names the old branch");
        await WaitUntilAsync(() => Shows(branches, "● feature"), "the Branches panel does not mark the new branch");
        Assert.False(Shows(branches, "● " + main));

        // Back to main: double-tap its row, the same gesture that checks a branch out.
        var mainRow = branches.Local.Single(r => r.Branch.Name == main);
        DoubleTap(LocalListOf(branches), mainRow);

        await WaitUntilAsync(() => Git("branch", "--show-current").Trim() == main,
            "double-tapping the branch did not switch back to it");
        await WaitUntilAsync(() => Shows(changes, main), "Git Changes does not name the branch switched back to");
        await WaitUntilAsync(() => StatusBarBranch(host) == main, "the status bar does not name the branch switched back to");
        await WaitUntilAsync(() => Shows(branches, "● " + main), "the Branches panel does not mark the branch switched back to");
        Assert.False(Shows(branches, "● feature"));
    }

    // ------------------------------------------------------------------
    // Journey 4: discarding a file's change, after confirming it, puts the
    // committed text back in the editor showing that file, which is clean.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task DiscardingAChangeRevertsTheOpenEditorToTheCommittedText()
    {
        var project = MakeRepoWithConsoleProject();

        using var host = new TestWindow(project);
        var vm = await OpenedRepositoryAsync(host);
        var changes = await ShowGitChangesAsync(host);

        await EditAndSaveAsync(host, vm, ProgramPath, EditedProgram);
        await WaitUntilAsync(() => changes.Unstaged.Any(r => r.Change.Path == "Program.vb"),
            "the saved file was not listed under Git Changes");

        var unstagedList = ChangeListsOf(changes).Unstaged;
        unstagedList.SelectedItem = changes.Unstaged.Single(r => r.Change.Path == "Program.vb");

        ContextMenus.ChooseForTests(changes.UnstagedMenu!, L(StringKeys.GitDiscardChanges));

        var confirm = await WaitForDialogAsync(host);
        Assert.NotNull(confirm);
        ClickButton(confirm!, b => b.Classes.Contains("primary"));
        await host.SettleAsync(5);

        await WaitUntilAsync(() => !changes.Unstaged.Any(r => r.Change.Path == "Program.vb"),
            "the discarded file is still listed under Git Changes");
        Assert.Equal(OriginalProgram, await File.ReadAllTextAsync(ProgramPath));

        // The editor showing the file is what a person looks at next: it must
        // show the committed text again, and not be left holding the edit.
        var document = vm.ActiveDocument!;
        Assert.Equal(ProgramPath, document.FilePath);
        Assert.Equal(OriginalProgram, document.Text);
        Assert.False(document.IsModified);
    }

    // ------------------------------------------------------------------
    // Journey 5: in a repository with no commit yet, a staged file goes back
    // to Changes when unstaged. Git refuses "restore --staged" without a HEAD,
    // and the panel must not leave the file staged in silence.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task UnstagingInARepositoryWithNoCommitYetPutsTheFileBackInChanges()
    {
        InitRepository();
        var project = CreateSolution(_root);

        using var host = new TestWindow(project);
        await OpenedRepositoryAsync(host);
        var changes = await ShowGitChangesAsync(host);

        await WaitUntilAsync(() => changes.Unstaged.Any(r => r.Change.Path == "Program.vb"),
            "the new file was not listed under Git Changes");

        var (stagedList, unstagedList) = ChangeListsOf(changes);

        DoubleTap(unstagedList, changes.Unstaged.Single(r => r.Change.Path == "Program.vb"));
        await WaitUntilAsync(() => changes.Staged.Any(r => r.Change.Path == "Program.vb"),
            "the new file could not be staged");

        DoubleTap(stagedList, changes.Staged.Single(r => r.Change.Path == "Program.vb"));

        await WaitUntilAsync(() => changes.Unstaged.Any(r => r.Change.Path == "Program.vb"),
            "unstaging the file in a repository with no commit left it staged");
        Assert.DoesNotContain(changes.Staged, r => r.Change.Path == "Program.vb");
        Assert.Equal("", Git("diff", "--cached", "--name-only").Trim());
    }

    // ------------------------------------------------------------------
    // Journey 6: the solution sits in a subfolder of the repository, as
    // many do. Git reports paths from the repository root, so staging and
    // diffing must work from there too.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task ASolutionInASubfolderOfTheRepositoryStagesAndDiffsItsFiles()
    {
        InitRepository();
        var project = CreateSolution(Path.Combine(_root, "Sub"));
        Git("add", "-A");
        Git("commit", "-q", "-m", "Initial-commit");

        using var host = new TestWindow(project);
        var vm = await OpenedRepositoryAsync(host);
        var changes = await ShowGitChangesAsync(host);

        await EditAndSaveAsync(host, vm, Path.Combine(_root, "Sub", "Program.vb"), EditedProgram);
        await WaitUntilAsync(() => changes.Unstaged.Any(r => r.Change.Path == "Sub/Program.vb"),
            "the saved file was not listed under Git Changes");

        var (_, unstagedList) = ChangeListsOf(changes);
        var subfolderRow = changes.Unstaged.Single(r => r.Change.Path == "Sub/Program.vb");
        GitDiffTabTesting.Click(unstagedList, subfolderRow);

        await WaitUntilAsync(
            () => GitDiffTabTesting.TabFor(host.Window, subfolderRow)?.View.Lines.Any(l => l.Kind == DiffLineKind.Added) == true,
            "the diff of a file in a subfolder shows no changed lines");
        Assert.Contains(GitDiffTabTesting.TabFor(host.Window, subfolderRow)!.View.Lines, l => l.Text == "+Module Launcher");

        DoubleTap(unstagedList, changes.Unstaged.Single(r => r.Change.Path == "Sub/Program.vb"));
        await WaitUntilAsync(() => changes.Staged.Any(r => r.Change.Path == "Sub/Program.vb"),
            "staging a file in a subfolder of the repository did nothing");
        Assert.Equal("Sub/Program.vb", Git("diff", "--cached", "--name-only").Trim());
    }

    // ------------------------------------------------------------------
    // Journey 7: a file moved with a rename is listed once, as renamed. Git
    // writes the old path as a record of its own after the new one, and it
    // must not turn into rows of its own.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task RenamingAFileListsOneRenamedFileAndNothingElse()
    {
        var project = MakeRepoWithConsoleProject();
        Git("mv", "Program.vb", "Launcher.vb");

        using var host = new TestWindow(project);
        var vm = await OpenedRepositoryAsync(host);
        await vm.RefreshRepositoryAsync();

        var changes = await ShowGitChangesAsync(host);
        await WaitUntilAsync(() => changes.Staged.Any(r => r.Change.Kind == FileChangeKind.Renamed),
            "the renamed file was not listed under Git Changes");

        var renamed = Assert.Single(changes.Staged);
        Assert.Equal("Launcher.vb", renamed.Change.Path);
        Assert.Empty(changes.Unstaged);
    }

    // ------------------------------------------------------------------
    // Journey 8: git refuses a stage because another git process holds the
    // index lock. The refusal must reach the output pane, not leave the file
    // where it was with nothing to say why.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task AStageGitRefusesIsReportedInTheOutputInsteadOfIgnored()
    {
        var project = MakeRepoWithConsoleProject();

        using var host = new TestWindow(project);
        var vm = await OpenedRepositoryAsync(host);
        var changes = await ShowGitChangesAsync(host);

        await EditAndSaveAsync(host, vm, ProgramPath, EditedProgram);
        await WaitUntilAsync(() => changes.Unstaged.Any(r => r.Change.Path == "Program.vb"),
            "the saved file was not listed under Git Changes");

        // A stale or concurrent index lock: git will not write the index.
        var indexLock = Path.Combine(_root, ".git", "index.lock");
        File.WriteAllText(indexLock, "");

        try
        {
            var before = vm.BuildOutput.Count;
            var (_, unstagedList) = ChangeListsOf(changes);
            DoubleTap(unstagedList, changes.Unstaged.Single(r => r.Change.Path == "Program.vb"));

            await WaitUntilAsync(() => vm.BuildOutput.Count > before,
                "a stage git refused left nothing in the output");
            Assert.Contains(vm.BuildOutput.Skip(before),
                line => line.StartsWith("[git]", StringComparison.Ordinal));
            Assert.DoesNotContain(changes.Staged, r => r.Change.Path == "Program.vb");
        }
        finally
        {
            File.Delete(indexLock);
        }
    }

    // ------------------------------------------------------------------
    // Journey 9: a changed line that begins with "--" or "++" is shown as a
    // removed or added line, not mistaken for the "---" and "+++" headers of
    // the file.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task ChangedLinesThatBeginWithDashesOrPlusesAreShownAsRemovedAndAdded()
    {
        var project = MakeRepoWithConsoleProject();

        var notes = Path.Combine(_root, "Notes.txt");
        File.WriteAllText(notes, "-- draft note\n++ count\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "Notes");

        File.WriteAllText(notes, "-- final note\n++ total\n");

        using var host = new TestWindow(project);
        var vm = await OpenedRepositoryAsync(host);
        var changes = await ShowGitChangesAsync(host);

        await vm.RefreshRepositoryAsync();
        await WaitUntilAsync(() => changes.Unstaged.Any(r => r.Change.Path == "Notes.txt"),
            "the edited notes file was not listed under Git Changes");

        var notesRow = changes.Unstaged.Single(r => r.Change.Path == "Notes.txt");
        GitDiffTabTesting.Click(ChangeListsOf(changes).Unstaged, notesRow);

        await WaitUntilAsync(() => GitDiffTabTesting.TabFor(host.Window, notesRow)?.View.Lines.Count > 0,
            "clicking the notes file did not open its diff");

        var diff = GitDiffTabTesting.TabFor(host.Window, notesRow)!.View;

        Assert.Contains(diff.Lines, l => l.Kind == DiffLineKind.Removed && l.Text == "--- draft note");
        Assert.Contains(diff.Lines, l => l.Kind == DiffLineKind.Removed && l.Text == "-++ count");
        Assert.Contains(diff.Lines, l => l.Kind == DiffLineKind.Added && l.Text == "+-- final note");
        Assert.Contains(diff.Lines, l => l.Kind == DiffLineKind.Added && l.Text == "+++ total");
    }

    // ------------------------------------------------------------------
    // Journey 10: a clicked file's diff is a document tab beside the editors,
    // never a panel in a tool area.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task ClickingAChangedFileOpensItsDiffAsADocumentTabAndNotAPanel()
    {
        var project = MakeRepoWithConsoleProject();

        using var host = new TestWindow(project);
        var vm = await OpenedRepositoryAsync(host);
        var changes = await ShowGitChangesAsync(host);

        await EditAndSaveAsync(host, vm, ProgramPath, EditedProgram);
        await WaitUntilAsync(() => changes.Unstaged.Any(r => r.Change.Path == "Program.vb"),
            "the saved file was not listed under Git Changes");

        var row = changes.Unstaged.Single(r => r.Change.Path == "Program.vb");

        // Selecting alone, or arrowing through the list, opens nothing.
        ChangeListsOf(changes).Unstaged.SelectedItem = row;
        await host.SettleAsync(3);
        Assert.Empty(host.Window.GitDiffTabsForTests.Documents);

        GitDiffTabTesting.Click(ChangeListsOf(changes).Unstaged, row);
        await WaitUntilAsync(() => GitDiffTabTesting.TabFor(host.Window, row) is not null,
            "clicking the file opened no tab");

        var tab = GitDiffTabTesting.TabFor(host.Window, row)!;
        var factory = host.Window.DockFactoryForTests;

        Assert.Contains(tab, factory.DocumentArea!.VisibleDockables!);
        Assert.Same(tab, factory.DocumentArea.ActiveDockable);
        Assert.DoesNotContain(tab, factory.BottomArea!.VisibleDockables!);
        Assert.Equal(GitDiffKey.ForChange(row.Change).Title, tab.Title);
        Assert.Contains("Program.vb", tab.Title);
    }

    // ------------------------------------------------------------------
    // Journey 11: clicking the same file again brings its tab to the front
    // instead of opening a second one.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task ClickingTheSameFileAgainFocusesItsExistingTab()
    {
        var project = MakeRepoWithConsoleProject();

        using var host = new TestWindow(project);
        var vm = await OpenedRepositoryAsync(host);
        var changes = await ShowGitChangesAsync(host);

        await EditAndSaveAsync(host, vm, ProgramPath, EditedProgram);
        await WaitUntilAsync(() => changes.Unstaged.Any(r => r.Change.Path == "Program.vb"),
            "the saved file was not listed under Git Changes");

        var row = changes.Unstaged.Single(r => r.Change.Path == "Program.vb");
        var list = ChangeListsOf(changes).Unstaged;

        GitDiffTabTesting.Click(list, row);
        await WaitUntilAsync(() => GitDiffTabTesting.TabFor(host.Window, row)?.View.Lines.Count > 0,
            "clicking the file opened no diff");

        var tab = GitDiffTabTesting.TabFor(host.Window, row)!;
        var factory = host.Window.DockFactoryForTests;

        // The user goes back to the editor...
        var editor = factory.DocumentArea!.VisibleDockables!.First(d => d is not GitDiffDocument);
        factory.SetActiveDockable(editor);
        Assert.NotSame(tab, factory.DocumentArea.ActiveDockable);

        // ...and clicks the already selected file again.
        GitDiffTabTesting.Click(list, row);

        // The click opens after the double-click interval, so that a double-click can stage instead.
        await WaitUntilAsync(() => ReferenceEquals(factory.DocumentArea.ActiveDockable, tab),
            "clicking the file again did not bring its tab to the front");

        Assert.Same(tab, Assert.Single(host.Window.GitDiffTabsForTests.Documents));
        Assert.Single(factory.DocumentArea.VisibleDockables!.OfType<GitDiffDocument>());
    }

    // ------------------------------------------------------------------
    // Journey 12: the staged and the unstaged side of one file are two
    // different diffs and two tabs.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task TheStagedAndTheUnstagedDiffOfOneFileAreSeparateTabs()
    {
        var project = MakeRepoWithConsoleProject();

        using var host = new TestWindow(project);
        var vm = await OpenedRepositoryAsync(host);
        var changes = await ShowGitChangesAsync(host);
        var (stagedList, unstagedList) = ChangeListsOf(changes);

        await EditAndSaveAsync(host, vm, ProgramPath, EditedProgram);
        await WaitUntilAsync(() => changes.Unstaged.Any(r => r.Change.Path == "Program.vb"),
            "the saved file was not listed under Git Changes");

        DoubleTap(unstagedList, changes.Unstaged.Single(r => r.Change.Path == "Program.vb"));
        await WaitUntilAsync(() => changes.Staged.Any(r => r.Change.Path == "Program.vb"),
            "the file was not staged");

        // A second edit on top of the staged one: the file is on both sides.
        await EditAndSaveAsync(host, vm, ProgramPath, EditedProgram + "' trailing note\n");
        await WaitUntilAsync(() => changes.Unstaged.Any(r => r.Change.Path == "Program.vb"),
            "the second edit was not listed as unstaged");

        var stagedRow = changes.Staged.Single(r => r.Change.Path == "Program.vb");
        var unstagedRow = changes.Unstaged.Single(r => r.Change.Path == "Program.vb");

        GitDiffTabTesting.Click(stagedList, stagedRow);
        GitDiffTabTesting.Click(unstagedList, unstagedRow);

        await WaitUntilAsync(
            () => host.Window.GitDiffTabsForTests.Documents.Count == 2
                && host.Window.GitDiffTabsForTests.Documents.All(d => d.View.Lines.Count > 0),
            "the two sides did not open two diffs");

        var staged = GitDiffTabTesting.TabFor(host.Window, stagedRow)!;
        var unstaged = GitDiffTabTesting.TabFor(host.Window, unstagedRow)!;

        Assert.NotSame(staged, unstaged);
        Assert.Contains(staged.View.Lines, l => l.Text == "+Module Launcher");
        Assert.DoesNotContain(staged.View.Lines, l => l.Text.Contains("trailing note", StringComparison.Ordinal));
        Assert.Contains(unstaged.View.Lines, l => l.Text == "+' trailing note");
        Assert.DoesNotContain(unstaged.View.Lines, l => l.Text == "+Module Launcher");
        Assert.NotEqual(staged.Title, unstaged.Title);
    }

    // ------------------------------------------------------------------
    // Journey 13: an open diff follows the file: an edit on disk that the
    // editor did not make, staging, and committing all update the tab.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task AnOpenDiffTabFollowsADiskEditAStageAndACommit()
    {
        var project = MakeRepoWithConsoleProject();

        using var host = new TestWindow(project);
        var vm = await OpenedRepositoryAsync(host);
        var changes = await ShowGitChangesAsync(host);
        var (stagedList, unstagedList) = ChangeListsOf(changes);

        await EditAndSaveAsync(host, vm, ProgramPath, EditedProgram);
        await WaitUntilAsync(() => changes.Unstaged.Any(r => r.Change.Path == "Program.vb"),
            "the saved file was not listed under Git Changes");

        var row = changes.Unstaged.Single(r => r.Change.Path == "Program.vb");

        GitDiffTabTesting.Click(unstagedList, row);
        await WaitUntilAsync(() => GitDiffTabTesting.TabFor(host.Window, row)?.View.Lines.Count > 0,
            "clicking the file opened no diff");

        var unstaged = GitDiffTabTesting.TabFor(host.Window, row)!;

        // No waiting for the watch: it is in place before the diff is read, so a
        // write after the diff is on screen cannot be missed.
        // Another program rewrites the file: no save in the editor, no click.
        File.WriteAllText(ProgramPath, EditedProgram + "' written by another program\n");

        await WaitUntilAsync(
            () => unstaged.View.Lines.Any(l => l.Text == "+' written by another program"),
            "an edit on disk did not reach the open diff tab");

        // Staged: the unstaged tab empties and the staged one has the lines.
        Git("add", "Program.vb");

        await WaitUntilAsync(() => unstaged.View.Lines.Count == 0,
            "staging the file left its unstaged tab showing the old diff");

        var stagedKey = new GitDiffKey(GitDiffSource.Staged, "Program.vb");

        await WaitUntilAsync(() => changes.Staged.Any(r => r.Change.Path == "Program.vb"),
            "the file did not move to the staged list");

        GitDiffTabTesting.Click(stagedList, changes.Staged.Single(r => r.Change.Path == "Program.vb"));
        await WaitUntilAsync(() => GitDiffTabTesting.TabFor(host.Window, stagedKey)?.View.Lines.Count > 0,
            "the staged diff did not open");

        var staged = GitDiffTabTesting.TabFor(host.Window, stagedKey)!;

        // Committed: nothing left to show in the staged tab.
        Git("commit", "-q", "-m", "Rewrite-program");

        await WaitUntilAsync(() => staged.View.Lines.Count == 0,
            "committing the file left its staged tab showing the old diff");
    }

    // ------------------------------------------------------------------
    // Journey 14: Git > History opens one Git History document with the
    // labels of every branch and tag; choosing a commit lists its files, and
    // choosing the menu again brings the same document back.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task GitHistoryOpensOneDocumentThatLabelsBranchesAndListsTheFilesOfACommit()
    {
        var project = MakeRepoWithConsoleProject();

        Git("branch", "feature");
        File.WriteAllText(Path.Combine(_root, "Second.vb"), "Module Second\nEnd Module\n");
        File.WriteAllText(Path.Combine(_root, "Third.vb"), "Module Third\nEnd Module\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "Two-files");
        Git("tag", "v1");

        using var host = new TestWindow(project);
        var vm = await OpenedRepositoryAsync(host);

        // An editor open too, so there is another tab to come back from.
        await vm.OpenFileAsync(ProgramPath);
        await host.SettleAsync(5);

        InvokeMenu(host.Window, L(StringKeys.MenuGit), L(StringKeys.MenuGitHistory));
        await host.SettleAsync(5);

        var document = host.Window.GitHistoryDocumentForTests!;
        var factory = host.Window.DockFactoryForTests;

        Assert.Contains(document, factory.DocumentArea!.VisibleDockables!);
        Assert.DoesNotContain(document, factory.BottomArea!.VisibleDockables!);

        await WaitUntilAsync(() => document.View.Entries.Count >= 2, "the history was not read");

        var top = document.View.Entries[0].Commit;

        Assert.Equal("Two-files", top.Subject);
        Assert.Contains(top.Refs, r => r.Kind == HistoryRefKind.Tag && r.Name == "v1");
        Assert.Contains(top.Refs, r => r.Kind == HistoryRefKind.LocalBranch && r.IsHead);
        Assert.Contains(document.View.Entries[1].Commit.Refs, r => r.Name == "feature");

        document.View.SelectCommit(top.Sha);
        await WaitUntilAsync(() => document.View.FileRows.Count == 2, "the files of the commit were not listed");

        Assert.Equal(["Second.vb", "Third.vb"], document.View.FileRows.Select(r => r.Change.Path).Order());

        // Once more from the menu: the same tab, not a second history.
        factory.SetActiveDockable(factory.DocumentArea.VisibleDockables!.First(d => d is not GitHistoryDocument));
        InvokeMenu(host.Window, L(StringKeys.MenuGit), L(StringKeys.MenuGitHistory));
        await host.SettleAsync(5);

        Assert.Same(document, host.Window.GitHistoryDocumentForTests);
        Assert.Same(document, factory.DocumentArea.ActiveDockable);
        Assert.Single(factory.DocumentArea.VisibleDockables!.OfType<GitHistoryDocument>());
    }

    // ------------------------------------------------------------------
    // Journey 15: the file is watched before its diff is first read; a write
    // between the read and the watch would be in neither.
    // Reintroduced once (watch updated after the read): the file was not
    // watched when the read started.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task AFileIsWatchedBeforeItsDiffIsFirstRead()
    {
        var project = MakeRepoWithConsoleProject();

        using var host = new TestWindow(project);
        await OpenedRepositoryAsync(host);

        var tabs = host.Window.GitDiffTabsForTests;
        var watchedWhenRead = false;

        await tabs.OpenAsync(
            new GitDiffKey(GitDiffSource.Unstaged, "Program.vb"),
            () =>
            {
                watchedWhenRead = tabs.WatchedFiles.Any(
                    path => string.Equals(Path.GetFileName(path), "Program.vb", StringComparison.Ordinal));

                return Task.FromResult("");
            });

        Assert.True(watchedWhenRead, "the file was not being watched when its diff was read");
    }

    // ------------------------------------------------------------------
    // Journey 16: updates of the watch run one after the other. A tab closed
    // while the first update was still asking git where the repository is
    // must not leave its file watched when the first update ends last.
    // Reintroduced once (no turn taken): the closed tab's file stayed watched.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task ATabClosedWhileTheWatchIsBeingSetUpLeavesNothingWatched()
    {
        var project = MakeRepoWithConsoleProject();

        using var host = new TestWindow(project);
        await OpenedRepositoryAsync(host);

        var tabs = host.Window.GitDiffTabsForTests;

        var opening = tabs.OpenAsync(
            new GitDiffKey(GitDiffSource.Unstaged, "Program.vb"), () => Task.FromResult(""));

        // Closed before the first update, which waits for git, has answered.
        tabs.Forget(Assert.Single(tabs.Documents));

        await opening;

        await WaitUntilAsync(() => tabs.WatchedFiles.Count == 0,
            "a closed tab's file is still being watched");
    }

    // ------------------------------------------------------------------
    // Journey 17: closing a diff tab releases its watch, and the same file
    // can be opened again afterwards.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task ClosingADiffTabReleasesItsWatchAndTheFileOpensAgain()
    {
        var project = MakeRepoWithConsoleProject();

        using var host = new TestWindow(project);
        var vm = await OpenedRepositoryAsync(host);
        var changes = await ShowGitChangesAsync(host);

        await EditAndSaveAsync(host, vm, ProgramPath, EditedProgram);
        await WaitUntilAsync(() => changes.Unstaged.Any(r => r.Change.Path == "Program.vb"),
            "the saved file was not listed under Git Changes");

        var row = changes.Unstaged.Single(r => r.Change.Path == "Program.vb");
        var list = ChangeListsOf(changes).Unstaged;
        var tabs = host.Window.GitDiffTabsForTests;

        GitDiffTabTesting.Click(list, row);
        await WaitUntilAsync(() => GitDiffTabTesting.TabFor(host.Window, row)?.View.Lines.Count > 0,
            "clicking the file opened no diff");

        Assert.Contains(tabs.WatchedFiles, path => Path.GetFileName(path) == "Program.vb");

        host.Window.DockFactoryForTests.CloseDockable(GitDiffTabTesting.TabFor(host.Window, row)!);

        await WaitUntilAsync(() => tabs.Documents.Count == 0 && tabs.WatchedFiles.Count == 0,
            "closing the tab left the file watched");

        GitDiffTabTesting.Click(list, row);
        await WaitUntilAsync(() => GitDiffTabTesting.TabFor(host.Window, row)?.View.Lines.Count > 0,
            "the file did not open again after its tab was closed");

        Assert.Single(tabs.Documents);
        Assert.Contains(tabs.WatchedFiles, path => Path.GetFileName(path) == "Program.vb");
    }

    // ------------------------------------------------------------------
    // Journey 18: a double-click stages the file and opens no tab. Avalonia
    // raises Tapped for each click and DoubleTapped after the second.
    // Reintroduced once (the diff opened by Tapped at once): a tab for the
    // unstaged side stayed open saying there were no changes.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task DoubleClickingAChangedFileStagesItWithoutOpeningADiffTab()
    {
        var project = MakeRepoWithConsoleProject();

        using var host = new TestWindow(project);
        var vm = await OpenedRepositoryAsync(host);
        var changes = await ShowGitChangesAsync(host);

        await EditAndSaveAsync(host, vm, ProgramPath, EditedProgram);
        await WaitUntilAsync(() => changes.Unstaged.Any(r => r.Change.Path == "Program.vb"),
            "the saved file was not listed under Git Changes");

        var row = changes.Unstaged.Single(r => r.Change.Path == "Program.vb");
        var list = ChangeListsOf(changes).Unstaged;

        list.SelectedItem = row;
        Dispatcher.UIThread.RunJobs();

        var item = list.ContainerFromItem(row)!;

        item.RaiseEvent(new TappedEventArgs(Control.TappedEvent, null!));
        item.RaiseEvent(new TappedEventArgs(Control.TappedEvent, null!));
        list.RaiseEvent(new TappedEventArgs(Control.DoubleTappedEvent, null!));

        await WaitUntilAsync(() => changes.Staged.Any(r => r.Change.Path == "Program.vb"),
            "the double-click did not stage the file");

        // Longer than any double-click interval.
        await host.SettleAsync(20);

        Assert.Empty(host.Window.GitDiffTabsForTests.Documents);
    }

    // ------------------------------------------------------------------
    // Journey 19: a file git has never seen shows as a new file in its tab.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task AnUntrackedFileOpensAsAWhollyNewFile()
    {
        var project = MakeRepoWithConsoleProject();

        File.WriteAllText(Path.Combine(_root, "Fresh.txt"), "first line\nsecond line\n");

        using var host = new TestWindow(project);
        var vm = await OpenedRepositoryAsync(host);
        var changes = await ShowGitChangesAsync(host);

        await vm.RefreshRepositoryAsync();
        await WaitUntilAsync(() => changes.Unstaged.Any(r => r.Change.Path == "Fresh.txt"),
            "the new file was not listed under Git Changes");

        var row = changes.Unstaged.Single(r => r.Change.Path == "Fresh.txt");
        Assert.Equal(FileChangeKind.Untracked, row.Change.Kind);

        GitDiffTabTesting.Click(ChangeListsOf(changes).Unstaged, row);
        await WaitUntilAsync(() => GitDiffTabTesting.TabFor(host.Window, row)?.View.Lines.Count > 0,
            "clicking the untracked file opened no diff");

        var lines = GitDiffTabTesting.TabFor(host.Window, row)!.View.Lines;

        Assert.Contains(lines, l => l.Kind == DiffLineKind.Added && l.Text == "+first line");
        Assert.Contains(lines, l => l.Kind == DiffLineKind.Added && l.Text == "+second line");
        Assert.Contains(lines, l => l.Kind == DiffLineKind.Header && l.Text.StartsWith("new file", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------
    // Journey 20: a staged rename opens as a rename of the old file with only
    // the edit as changed lines, not as a file that is wholly new.
    // Reintroduced once (the old path dropped): the tab said "new file".
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task AStagedRenameWithAnEditOpensAsARenameOfTheOldFile()
    {
        var project = MakeRepoWithConsoleProject();

        Git("mv", "Program.vb", "Renamed.vb");
        File.WriteAllText(Path.Combine(_root, "Renamed.vb"), OriginalProgram + "' added after the rename\n");
        Git("add", "-A");

        using var host = new TestWindow(project);
        await OpenedRepositoryAsync(host);
        var changes = await ShowGitChangesAsync(host);

        await WaitUntilAsync(() => changes.Staged.Any(r => r.Change.Path == "Renamed.vb"),
            "the renamed file was not listed as staged");

        var row = changes.Staged.Single(r => r.Change.Path == "Renamed.vb");

        GitDiffTabTesting.Click(ChangeListsOf(changes).Staged, row);
        await WaitUntilAsync(() => GitDiffTabTesting.TabFor(host.Window, row)?.View.Lines.Count > 0,
            "clicking the renamed file opened no diff");

        var lines = GitDiffTabTesting.TabFor(host.Window, row)!.View.Lines;

        Assert.Contains(lines, l => l.Text == "rename from Program.vb");
        Assert.Contains(lines, l => l.Kind == DiffLineKind.Added && l.Text == "+' added after the rename");
        Assert.DoesNotContain(lines, l => l.Kind == DiffLineKind.Added && l.Text == "+Module Program");
    }

    // ------------------------------------------------------------------
    // Journey 21: the diff tabs and the history belong to a repository. When
    // the solution moves to another repository, or to none, they close.
    // Reintroduced once (the history reloaded without comparing repositories):
    // the history kept showing the first repository under the second solution.
    // ------------------------------------------------------------------
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpeningASolutionOfAnotherRepositoryOrOfNoneClosesTheGitDocuments(bool otherIsARepository)
    {
        var project = MakeRepoWithConsoleProject();
        var other = Directory.CreateTempSubdirectory("basalt-git-other-").FullName;

        try
        {
            var otherProject = CreateSolution(other);

            if (otherIsARepository)
            {
                Assert.True(await Basalt.Workspace.GitSourceControlService.InitializeAsync(other, "First commit"),
                    "git could not start the second repository");
            }

            File.WriteAllText(ProgramPath, EditedProgram);

            using var host = new TestWindow(project);
            var vm = await OpenedRepositoryAsync(host);
            var changes = await ShowGitChangesAsync(host);

            await vm.RefreshRepositoryAsync();
            await WaitUntilAsync(() => changes.Unstaged.Any(r => r.Change.Path == "Program.vb"),
                "the edited file was not listed under Git Changes");

            var row = changes.Unstaged.Single(r => r.Change.Path == "Program.vb");

            GitDiffTabTesting.Click(ChangeListsOf(changes).Unstaged, row);
            await WaitUntilAsync(() => GitDiffTabTesting.TabFor(host.Window, row)?.View.Lines.Count > 0,
                "clicking the file opened no diff");

            InvokeMenu(host.Window, L(StringKeys.MenuGit), L(StringKeys.MenuGitHistory));
            await WaitUntilAsync(() => host.Window.GitHistoryDocumentForTests?.View.Entries.Count > 0,
                "the history was not read");

            await vm.OpenSolutionAsync(otherProject);

            await WaitUntilAsync(
                () => host.Window.GitDiffTabsForTests.Documents.Count == 0
                    && host.Window.GitHistoryDocumentForTests is null,
                "the first repository's diff tab or history stayed open under the other solution");

            Assert.Equal(otherIsARepository, vm.Repository is not null);
        }
        finally
        {
            try { Directory.Delete(other, true); }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
