using System.Runtime.InteropServices;

namespace StreamSift;

internal sealed partial class MainForm
{
    private const int ShowMaximized = 3, ShowRestored = 9;
    private const int SystemCommand = 0x0112, SystemCommandMask = 0xfff0, MinimizeWindow = 0xf020;
    private TrayIcon? trayIcon;
    private FormWindowState restoreWindowState;
    private Rectangle? boundsBeforeTray;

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
        menu.Items.Add(MenuCommand.Create("&Now Playing...", ShowTrayPlayer));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(MenuCommand.Create("E&xit", QuitApplication));
        trayIcon = new(Handle, Icon ?? System.Drawing.SystemIcons.Application, menu, RestoreFromTray);
        UpdatePlaybackCaption();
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
            boundsBeforeTray ??= RestoreBounds;
            Hide();
        });
    }

    private void ToggleMainWindow(nint foreground)
    {
        if (closing || IsDisposed) return;
        if (!Enabled)
        {
            Application.OpenForms.Cast<Form>().LastOrDefault(form => form.Modal && form.Visible && form.Enabled)?.Activate();
            return;
        }
        if (Visible && WindowState != FormWindowState.Minimized &&
            (foreground == Handle || (playerView?.Owner == this && foreground == playerView.Handle)))
            WindowState = FormWindowState.Minimized;
        else RestoreFromTray();
    }

    internal void RestoreFromTray()
    {
        if (closing || IsDisposed) return;
        var state = restoreWindowState;
        bool restore = !Visible || WindowState == FormWindowState.Minimized;
        Show();
        if (restore)
        {
            ShowWindow(Handle, state == FormWindowState.Maximized ? ShowMaximized : ShowRestored);
            if (state == FormWindowState.Normal && boundsBeforeTray is { Width: > 0, Height: > 0 } bounds &&
                Screen.AllScreens.Any(screen => screen.WorkingArea.IntersectsWith(bounds)))
                Bounds = bounds;
            boundsBeforeTray = null;
        }
        Activate();
        // Explorer can finish its keyboard action after the tray callback returns.
        BeginInvoke(CompleteShellActivation);
    }

    private void CompleteShellActivation()
    {
        if (closing || IsDisposed || !Visible || WindowState == FormWindowState.Minimized) return;
        nint foreground = GetForegroundWindow();
        if (foreground == Handle) return;
        uint thread = GetWindowThreadProcessId(foreground, out uint foregroundProcess);
        GetWindowThreadProcessId(GetShellWindow(), out uint shellProcess);
        if (thread == 0 || shellProcess == 0 || foregroundProcess != shellProcess) return;

        uint current = GetCurrentThreadId();
        bool attached = thread != current && AttachThreadInput(current, thread, true);
        try
        {
            if (GetForegroundWindow() == foreground) SetForegroundWindow(Handle);
        }
        finally
        {
            if (attached) AttachThreadInput(current, thread, false);
        }
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll")]
    private static extern nint GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint from, uint to, [MarshalAs(UnmanagedType.Bool)] bool attach);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);

    private void QuitApplication() => Close();

    private void DisposeTrayIcon()
    {
        trayIcon?.Dispose();
        trayIcon = null;
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x0312) { GlobalTransport(message.WParam.ToInt32()); return; }
        if (message.Msg == SystemCommand && ((long)message.WParam & SystemCommandMask) == MinimizeWindow &&
            trayIcon?.IsAvailable == true && WindowState == FormWindowState.Normal)
            boundsBeforeTray = Bounds;
        if (trayIcon?.HandleMessage(message) != true) base.WndProc(ref message);
    }
}

