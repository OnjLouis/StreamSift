namespace StreamSift;

internal sealed partial class MainForm
{
    private NotifyIcon? trayIcon;
    private bool exitRequested;

    private void UpdateTrayIcon()
    {
        if (!preferences.CloseToTray)
        {
            DisposeTrayIcon();
            return;
        }

        if (trayIcon != null) return;
        var menu = new ContextMenuStrip();
        menu.Items.Add(MenuCommand.Create("&Open StreamSift", RestoreFromTray));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(MenuCommand.Create("E&xit", QuitApplication));
        trayIcon = new NotifyIcon
        {
            Icon = Icon ?? System.Drawing.SystemIcons.Application,
            Text = Program.Name,
            ContextMenuStrip = menu,
            Visible = true
        };
        trayIcon.DoubleClick += (_, _) => RestoreFromTray();
    }

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    private void QuitApplication()
    {
        exitRequested = true;
        Close();
    }

    private void DisposeTrayIcon()
    {
        if (trayIcon == null) return;
        trayIcon.Visible = false;
        trayIcon.ContextMenuStrip?.Dispose();
        trayIcon.Dispose();
        trayIcon = null;
    }
}

