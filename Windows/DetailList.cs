namespace StreamSift;

internal sealed class DetailList : AppearanceList
{
    private DetailRow[] rows = [];
    internal DetailRow? SelectedDetail => SelectedItems.Count == 1 ? SelectedItems[0].Tag as DetailRow : null;
    internal bool CanSearch;
    internal event Action<DetailAction, DetailRow>? Command;

    internal DetailList()
    {
        AccessibleName = "Details";
        View = View.Details;
        HeaderStyle = ColumnHeaderStyle.None;
        MultiSelect = false;
        FullRowSelect = true;
        HideSelection = false;
        Columns.Add("Detail", 560);
    }

    internal void ShowRows(DetailRow[] next)
    {
        if (rows.SequenceEqual(next)) return;
        var previous = SelectedDetail?.Kind;
        rows = next;
        BeginUpdate();
        try
        {
            Items.Clear();
            foreach (var row in next)
                Items.Add(new ListViewItem(row.Preview) { Tag = row });
            if (next.Length == 0) return;
            var index = Array.FindIndex(next, row => row.Kind == previous);
            SelectRow(Items[Math.Max(0, index)]);
        }
        finally { EndUpdate(); }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (Columns.Count > 0) Columns[0].Width =
            Math.Max(140, ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 4);
    }

    internal static DetailAction? ActionFor(Keys key, DetailRow row, bool canSearch) => key switch
    {
        Keys.Enter when canSearch => row.EnterAction,
        Keys.Shift | Keys.Enter when canSearch && row.Kind == DetailKind.StreamAddress && row.Server != null => DetailAction.ScanServer,
        Keys.Alt | Keys.Shift | Keys.Enter when row.SourcePlaylist != null => DetailAction.AddPlaylist,
        Keys.Alt | Keys.Enter when row.Address != null => DetailAction.OpenBrowser,
        Keys.Control | Keys.C => DetailAction.Copy,
        Keys.F4 => DetailAction.Review,
        _ => null
    };

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (SelectedDetail is not DetailRow row) return base.ProcessCmdKey(ref msg, keyData);
        if (StreamList.OpensMenu(keyData)) { OpenMenu(null); return true; }
        if (ActionFor(keyData, row, CanSearch) is DetailAction action)
        {
            Command?.Invoke(action, row);
            return true;
        }
        return keyData is Keys.Enter or (Keys.Shift | Keys.Enter) || base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnItemActivate(EventArgs e)
    {
        base.OnItemActivate(e);
        if (CanSearch && SelectedDetail is { EnterAction: { } action } row) Command?.Invoke(action, row);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg != NativeRowMenu.ContextMessage) { base.WndProc(ref m); return; }
        int xy = unchecked((int)m.LParam.ToInt64());
        if (xy == -1) { OpenMenu(null); return; }
        var screen = new Point(unchecked((short)xy), unchecked((short)(xy >> 16)));
        var point = PointToClient(screen);
        if (GetItemAt(point.X, point.Y) is not ListViewItem item) return;
        SelectRow(item);
        OpenMenu(screen);
    }

    private void SelectRow(ListViewItem item)
    {
        item.Selected = true;
        item.Focused = true;
        item.EnsureVisible();
    }

    internal static List<(int Id, string Caption, bool Enabled)> MenuItems(DetailRow row, bool canSearch)
    {
        var commands = new List<(int Id, string Caption, bool Enabled)>();
        const string scan = "Scan strea&m server";
        if (row.EnterAction is { } action)
        {
            var label = action switch
            {
                DetailAction.SavePlaylist => "&Save playlist...",
                DetailAction.ScanServer => scan,
                _ => "&Search this address"
            };
            commands.Add(((int)action, label + "\tEnter", canSearch));
        }
        if (row.SourcePlaylist != null)
            commands.Add(((int)DetailAction.AddPlaylist, "Add playlist to &Favourites\tAlt+Shift+Enter", true));
        if (row.Address != null) commands.Add(((int)DetailAction.OpenBrowser, "&Open in browser\tAlt+Enter", true));
        commands.Add(((int)DetailAction.Copy, (row.Address == null ? "&Copy value" : "&Copy address") + "\tCtrl+C", true));
        commands.Add(((int)DetailAction.Review, "Re&view text...\tF4", true));
        if (row.Kind == DetailKind.StreamAddress && row.Server != null)
            commands.Add(((int)DetailAction.ScanServer, scan + "\tShift+Enter", canSearch));
        return commands;
    }

    private void OpenMenu(Point? screen)
    {
        if (SelectedDetail is not DetailRow row || FindForm() is not Form owner) return;
        var bounds = SelectedItems[0].Bounds;
        var picked = NativeRowMenu.Show(owner, screen ?? PointToScreen(new Point(bounds.Left + 10, bounds.Bottom)),
            MenuItems(row, CanSearch));
        if (picked != 0) Command?.Invoke((DetailAction)picked, row);
    }
}
