[assembly: System.Reflection.Metadata.MetadataUpdateHandler(typeof(System.Windows.Forms.Internal.HotReloadRepaint))]

namespace System.Windows.Forms.Internal;

/// <summary>
/// Repaints the open forms after Hot Reload changed the program's code, so an edited Paint handler or drawing
/// method shows its new output without the user having to cover and uncover the window.
/// </summary>
/// <remarks>
/// The runtime does not call this itself: the agent that applied the update looks for every
/// MetadataUpdateHandler attribute and calls ClearCache, then UpdateApplication, on its own thread. Each form is
/// reached through BeginInvoke, because controls are only touched on the thread that owns them.
/// </remarks>
internal static class HotReloadRepaint
{
    /// <summary>Called after an update with the types it changed, or null when they are not known.</summary>
    public static void UpdateApplication(Type[]? updatedTypes)
    {
        foreach (var form in Application.OpenForms.Snapshot())
        {
            if (form.IsDisposed || !form.IsHandleCreated) continue;

            try
            {
                form.BeginInvoke(() => form.Invalidate(invalidateChildren: true));
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // Closed between the check and the call; there is nothing left to repaint.
            }
        }
    }
}
