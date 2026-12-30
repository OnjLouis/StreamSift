namespace StreamSift;

internal sealed partial class MainWindow
{
    private TrayIcon? trayIcon;
    private uint trayTimer;
    private bool exitRequested;

    internal void UpdateTrayIcon()
    {
        if (!preferences.CloseToTray)
        {
            DisposeTrayIcon();
            return;
        }
        if (trayIcon != null) return;
        trayIcon = new(Window.Present, () =>
        {
            if (playerWindow == null) TogglePlayer();
            else playerWindow.Present();
        }, QuitApplication);
        UpdatePlaybackCaption();
        _ = RefreshTrayAsync();
        trayTimer = GLib.Functions.TimeoutAddSeconds(GLib.Constants.PRIORITY_DEFAULT_IDLE, 5, () =>
        {
            _ = RefreshTrayAsync();
            return true;
        });
    }

    private async Task RefreshTrayAsync()
    {
        if (trayIcon is not { } tray) return;
        await tray.RefreshAsync();
        if (trayIcon == tray && !tray.IsAvailable && !Window.Visible && !closing)
        {
            // If the panel exits while the window is hidden, make the window reachable again.
            Window.SetVisible(true);
            Window.Minimize();
        }
    }

    private void QuitApplication()
    {
        exitRequested = true;
        Window.Close();
    }

    private void DisposeTrayIcon()
    {
        if (trayTimer != 0)
        {
            GLib.Functions.SourceRemove(trayTimer);
            trayTimer = 0;
        }
        trayIcon?.Dispose();
        trayIcon = null;
    }
}

