namespace StreamSift;

internal sealed partial class MainForm
{
    private TrayIcon? trayIcon;
    private FormWindowState restoreWindowState;

    private void UpdateTrayIcon()
    {
        if (!preferences.CloseToTray)
        {
            DisposeTrayIcon();
            return;
        }

        if (trayIcon != null || !IsHandleCreated) return;
        var menu = new ContextMenuStrip();
        menu.Items.Add(MenuCommand.Create("&Open StreamSift", RestoreFromTray));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(MenuCommand.Create("E&xit", QuitApplication));
        trayIcon = new(Handle, Icon ?? System.Drawing.SystemIcons.Application, menu, RestoreFromTray);
    }

    private void UpdateTrayWindowState()
    {
        if (WindowState != FormWindowState.Minimized)
        {
            restoreWindowState = WindowState;
            return;
        }
        if (trayIcon?.IsAvailable != true || !Visible || closing) return;
        // Let the shell finish minimizing before removing the window from the taskbar.
        BeginInvoke(() =>
        {
            if (trayIcon?.IsAvailable != true || WindowState != FormWindowState.Minimized || !Visible || closing) return;
            RememberLastResults();
            Hide();
        });
    }

    internal void RestoreFromTray()
    {
        if (closing || IsDisposed) return;
        if (WindowState == FormWindowState.Minimized) WindowState = restoreWindowState;
        Show();
        Activate();
    }

    private void QuitApplication() => Close();

    private void DisposeTrayIcon()
    {
        trayIcon?.Dispose();
        trayIcon = null;
    }

    protected override void WndProc(ref Message message)
    {
        if (trayIcon?.HandleMessage(message) != true) base.WndProc(ref message);
    }
}

