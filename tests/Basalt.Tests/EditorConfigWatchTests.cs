using Basalt.Workspace.CodeStyle;

namespace Basalt.Tests;

/// <summary>
/// The .editorconfig watch looks at the solution's folders with watchers and at the folders above them
/// by timestamp: a watcher on a parent folder (the root of the disk included) makes macOS report every
/// file written beside the solution to the IDE.
/// </summary>
/// <remarks>
/// Defect reintroduced once: a watcher on every folder above the solution, as before. The test of the
/// watched folders failed, listing the temp folder and the root of the disk.
/// </remarks>
public sealed class EditorConfigWatchTests : IDisposable
{
    private readonly string _parent = Directory.CreateTempSubdirectory("basalt-watch-parent-").FullName;
    private readonly string _solution;

    public EditorConfigWatchTests()
    {
        _solution = Directory.CreateDirectory(Path.Combine(_parent, "Solution")).FullName;
    }

    public void Dispose()
    {
        try { Directory.Delete(_parent, recursive: true); } catch (IOException) { }
    }

    private static async Task<bool> WaitAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (condition()) return true;

            await Task.Delay(50);
        }

        return condition();
    }

    [Fact]
    public void OnlyTheSolutionFolderIsWatchedAndNoFolderAboveIt()
    {
        using var watch = new EditorConfigWatch([_solution], () => { });

        Assert.Equal([_solution], watch.WatchedFolders);
        Assert.DoesNotContain(Path.GetPathRoot(_solution)!, watch.WatchedFolders);
        Assert.Contains(_parent, watch.ParentFolders);
        Assert.Contains(Path.GetPathRoot(_solution)!, watch.ParentFolders);
    }

    [Fact]
    public async Task AnEditorConfigWrittenInsideTheSolutionIsAnnounced()
    {
        var settled = 0;
        using var watch = new EditorConfigWatch([_solution], () => Interlocked.Increment(ref settled));

        var nested = Directory.CreateDirectory(Path.Combine(_solution, "Sub", "Deeper")).FullName;
        await File.WriteAllTextAsync(Path.Combine(nested, ".editorconfig"), "root = true\n");

        Assert.True(await WaitAsync(() => Volatile.Read(ref settled) > 0), "an .editorconfig below the solution was not noticed.");
    }

    [Fact]
    public async Task AnEditorConfigAboveTheSolutionIsAnnouncedWhenItsTimestampChanges()
    {
        var settled = 0;
        using var watch = new EditorConfigWatch(
            [_solution], () => Interlocked.Increment(ref settled), TimeSpan.FromMilliseconds(100));

        var file = Path.Combine(_parent, ".editorconfig");
        await File.WriteAllTextAsync(file, "root = true\n");

        Assert.True(await WaitAsync(() => Volatile.Read(ref settled) == 1), "the new file above the solution was not noticed.");

        await File.WriteAllTextAsync(file, "root = true\n[*.vb]\nindent_size = 2\n");

        Assert.True(await WaitAsync(() => Volatile.Read(ref settled) == 2), "the edit of the file above the solution was not noticed.");

        File.Delete(file);

        Assert.True(await WaitAsync(() => Volatile.Read(ref settled) == 3), "the deletion of the file above the solution was not noticed.");
    }

    [Fact]
    public async Task FilesWrittenBesideTheSolutionAreNotAnnounced()
    {
        var settled = 0;
        using var watch = new EditorConfigWatch(
            [_solution], () => Interlocked.Increment(ref settled), TimeSpan.FromMilliseconds(100));

        for (var index = 0; index < 200; index++)
        {
            await File.WriteAllTextAsync(Path.Combine(_parent, "beside" + index + ".txt"), "x");
        }

        await Task.Delay(800);

        Assert.Equal(0, Volatile.Read(ref settled));
    }
}
