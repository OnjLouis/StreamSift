using System.Runtime.InteropServices;

namespace StreamSift;

internal sealed class TrayIcon : IDisposable
{
    private const uint AddIcon = 0, ModifyIcon = 1, DeleteIcon = 2, ReturnFocus = 3, SetVersion = 4;
    private const uint NotifyIconVersion = 4;
    private const uint CallbackMessage = 0x8041; // WM_APP + 65
    private const uint IconId = 1;
    private const uint SendMessages = 1, ShowIcon = 2, ToolTip = 4, UseStandardToolTip = 0x80;
    private const int ContextMenuMessage = 0x007B, LeftDoubleClick = 0x0203, Select = 0x0400, KeySelect = 0x0401;
    private static readonly int TaskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly ContextMenuStrip menu;
    private readonly Action activate;
    private readonly Icon icon;
    private IconData data;

    internal bool IsAvailable { get; private set; }

    internal TrayIcon(nint window, Icon icon, ContextMenuStrip menu, Action activate)
    {
        this.icon = icon;
        this.menu = menu;
        this.activate = activate;
        data = new()
        {
            Size = (uint)Marshal.SizeOf<IconData>(),
            Window = window,
            Id = IconId,
            Flags = SendMessages | ShowIcon | ToolTip | UseStandardToolTip,
            Callback = CallbackMessage,
            Icon = icon.Handle,
            Tip = Program.Name,
            Version = NotifyIconVersion
        };
        menu.Closed += (_, args) =>
        {
            if (IsAvailable && args.CloseReason != ToolStripDropDownCloseReason.ItemClicked)
                ShellNotifyIcon(ReturnFocus, ref data);
        };
        Register();
    }

    internal void SetTitle(string caption)
    {
        if (caption.Length > 127) caption = caption[..(char.IsHighSurrogate(caption[126]) ? 126 : 127)];
        if (data.Tip == caption) return;
        data.Tip = caption;
        if (IsAvailable) ShellNotifyIcon(ModifyIcon, ref data);
    }

    private void Register()
    {
        IsAvailable = ShellNotifyIcon(AddIcon, ref data);
        GC.KeepAlive(icon);
        if (!IsAvailable || ShellNotifyIcon(SetVersion, ref data)) return;
        ShellNotifyIcon(DeleteIcon, ref data);
        IsAvailable = false;
    }

    internal bool HandleMessage(Message message)
    {
        if (message.Msg == TaskbarCreated) Register();
        if (!IsAvailable || message.Msg != CallbackMessage) return false;

        // Version 4 distinguishes keyboard activation from the context-menu key.
        uint notification = unchecked((uint)message.LParam);
        if ((notification >> 16) != IconId) return false;
        switch ((ushort)notification)
        {
            case Select:
            case KeySelect:
            case LeftDoubleClick:
                activate();
                break;
            case ContextMenuMessage:
                SetForegroundWindow(data.Window);
                var identifier = new IconIdentifier
                {
                    Size = (uint)Marshal.SizeOf<IconIdentifier>(),
                    Window = data.Window,
                    Id = data.Id
                };
                var anchor = ShellNotifyIconGetRect(ref identifier, out var bounds) == 0
                    ? new Point(bounds.Left, bounds.Top)
                    : Cursor.Position;
                menu.Show(anchor, ToolStripDropDownDirection.AboveRight);
                break;
        }
        return true;
    }

    public void Dispose()
    {
        if (IsAvailable) ShellNotifyIcon(DeleteIcon, ref data);
        IsAvailable = false;
        menu.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct IconData
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, Callback;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string? Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string? InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconIdentifier
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public Guid Guid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellNotifyIcon(uint message, ref IconData data);

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconGetRect")]
    private static extern int ShellNotifyIconGetRect(ref IconIdentifier identifier, out Rect bounds);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);
}
