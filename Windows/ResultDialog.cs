using System.Globalization;

namespace StreamSift;

internal sealed class ResultDialog : AppearanceForm
{
    private readonly Action openManual;
    private readonly (Control Input, string Help)[] fields;
    private readonly Button primary;

    private ResultDialog(string title, string action, Action openManual,
        params (string Label, Control Input, string Help)[] rows) : this(title, action, openManual, 255, rows) { }

    private ResultDialog(string title, string action, Action openManual, int inputWidth,
        params (string Label, Control Input, string Help)[] rows) : this(title, action, openManual, inputWidth, null, rows) { }

    private ResultDialog(string title, string action, Action openManual, int inputWidth, string? inlineActionHelp,
        params (string Label, Control Input, string Help)[] rows)
    {
        this.openManual = openManual;
        fields = rows.Select(r => (r.Input, r.Help)).ToArray();
        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = MaximizeBox = false;
        AutoScaleMode = AutoScaleMode.Font;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        bool inlineAction = inlineActionHelp != null;
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = inlineAction ? 3 : 2, AutoSize = true, Padding = new(10)
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, inputWidth));
        if (inlineAction) grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        for (int row = 0; row < rows.Length; row++)
        {
            var (caption, input, _) = rows[row];
            var label = new Label
            {
                Text = caption, Anchor = AnchorStyles.Left, AutoSize = true,
                TabIndex = 2 * row + (inlineAction && row > 0 ? 1 : 0)
            };
            input.TabIndex = label.TabIndex + 1;
            input.Dock = DockStyle.Fill;
            grid.Controls.Add(label, 0, row);
            grid.Controls.Add(input, 1, row);
            if (inlineAction && row > 0) grid.SetColumnSpan(input, 2);
        }
        primary = new Button { Text = action, AutoSize = true, DialogResult = DialogResult.OK, TabIndex = 0 };
        var cancel = new Button { Text = "&Cancel", AutoSize = true, DialogResult = DialogResult.Cancel, TabIndex = 1 };
        var buttons = new FlowLayoutPanel
        {
            AutoSize = true, Dock = DockStyle.Fill, TabIndex = rows.Length * 2 + (inlineAction ? 1 : 0), WrapContents = false
        };
        if (inlineActionHelp != null)
        {
            primary.TabIndex = fields[0].Input.TabIndex + 1;
            grid.Controls.Add(primary, 2, 0);
            fields = [..fields, (primary, inlineActionHelp)];
        }
        else buttons.Controls.Add(primary);
        buttons.Controls.Add(cancel);
        grid.Controls.Add(buttons, 0, rows.Length);
        grid.SetColumnSpan(buttons, grid.ColumnCount);
        Controls.Add(grid);
        AcceptButton = primary;
        CancelButton = cancel;
        Shown += (_, _) => fields[0].Input.Focus();
    }

    internal static ResultDialog PodcastPicker(IReadOnlyList<PodcastShow> shows, PodcastShow? selected, Action openManual,
        out Func<PodcastShow> read)
    {
        var list = new ListBox { AccessibleName = "Podcast shows", Height = 160, HorizontalScrollbar = true };
        list.Items.AddRange(shows.Select(show => show.Publisher == null ? show.Title : $"{show.Title}, {show.Publisher}").ToArray());
        list.SelectedIndex = Math.Max(0, Array.FindIndex(shows.ToArray(), show => show == selected));
        read = () => shows[list.SelectedIndex];
        var dialog = new ResultDialog("Choose a podcast", "&Open episodes", openManual, 475,
            ("Podcast &shows:", list, "Use the arrow keys to choose a show. Enter opens its episodes. Escape closes the picker."));
        list.MouseDoubleClick += (_, e) =>
        {
            if (list.IndexFromPoint(e.Location) >= 0) dialog.primary.PerformClick();
        };
        return dialog;
    }

    internal static ResultDialog GenrePicker(string current, Action openManual, out Func<string> read)
    {
        var filter = new TextBox { AccessibleName = "Filter genres", MaxLength = 96 };
        var list = new ListBox { AccessibleName = "Radio genres", Height = 200 };
        list.Items.AddRange(RadioGenres.Names.ToArray());
        list.SelectedIndex = Math.Max(0, list.FindStringExact(current.Trim()));
        read = () => (string)list.SelectedItem!;
        var dialog = new ResultDialog("Browse genres", "&Search", openManual, 290,
            "Search for live stations in the selected genre. Press Enter to start the search and close the picker.",
            ("&Filter genres:", filter, "Type part of a genre name. Down Arrow moves to the first match. Enter searches for the selected genre. Escape closes the picker."),
            ("Radio &genres:", list, "Use the arrow keys to choose a genre. Enter searches for live stations. Escape closes the picker."));
        filter.TextChanged += (_, _) =>
        {
            var selected = list.SelectedItem as string;
            var term = filter.Text.Trim().Replace("&", " and ", StringComparison.Ordinal);
            const CompareOptions options = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreSymbols;
            list.BeginUpdate();
            try
            {
                list.Items.Clear();
                list.Items.AddRange(RadioGenres.Names.Where(name => CultureInfo.InvariantCulture.CompareInfo.IndexOf(
                    name.Replace("&", " and ", StringComparison.Ordinal), term, options) >= 0).ToArray());
                if (list.Items.Count != 0)
                    list.SelectedIndex = selected == null ? 0 : Math.Max(0, list.FindStringExact(selected));
            }
            finally { list.EndUpdate(); }
            dialog.primary.Enabled = list.SelectedIndex >= 0;
        };
        filter.PreviewKeyDown += (_, e) =>
        {
            if (e.KeyData == Keys.Down) e.IsInputKey = true;
        };
        filter.KeyDown += (_, e) =>
        {
            if (e.KeyData != Keys.Down || list.Items.Count == 0) return;
            list.SelectedIndex = 0;
            list.Focus();
            e.SuppressKeyPress = true;
        };
        list.MouseDoubleClick += (_, e) =>
        {
            if (list.IndexFromPoint(e.Location) >= 0) dialog.primary.PerformClick();
        };
        return dialog;
    }

    internal static ResultDialog Filter(IReadOnlyList<Station> stations, ResultView current, Action openManual, out Func<ResultView> read)
    {
        var formats = ResultView.Formats(stations);
        var orders = ResultView.AvailableOrders(stations);
        bool tracks = stations.Any(s => s.IsTrack);
        var format = new ComboBox { AccessibleName = "Format", DropDownStyle = ComboBoxStyle.DropDownList };
        var sort = new ComboBox { AccessibleName = "Sort by", DropDownStyle = ComboBoxStyle.DropDownList };
        format.Items.Add("All formats");
        format.Items.AddRange(formats);
        sort.Items.AddRange(orders.Select(order => ResultView.OrderLabel(order, tracks)).ToArray());
        format.SelectedIndex = Array.IndexOf(formats, current.Format) + 1;
        sort.SelectedIndex = Math.Max(0, Array.IndexOf(orders, current.Order));
        read = () => new(format.SelectedIndex > 0 ? formats[format.SelectedIndex - 1] : null, orders[sort.SelectedIndex]);
        return new ResultDialog("Filter and sort", "&Apply", openManual,
            ("&Format:", format, "Show all formats or a format found in the current search."),
            ("&Sort by:", sort, tracks ? "Choose listed order, track name or available file and episode metadata. Missing values appear last."
                : "Choose search order, station name, bitrate or listeners where reported. Unknown counts and bitrates appear last."));
    }

    internal static ResultDialog Find(string current, Action openManual, out Func<string> read)
    {
        var input = new TextBox { AccessibleName = "Find what", Text = current, MaxLength = 256 };
        read = () => input.Text.Trim();
        var dialog = new ResultDialog("Find in results", "&Find", openManual,
            ("Find &what:", input, "Find visible results by name, format, address, bitrate or listener count where available."));
        void Update() => dialog.primary.Enabled = !string.IsNullOrWhiteSpace(input.Text);
        input.TextChanged += (_, _) => Update();
        dialog.Shown += (_, _) => input.SelectAll();
        Update();
        return dialog;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData != Keys.F1) return base.ProcessCmdKey(ref msg, keyData);
        var control = fields.FirstOrDefault(f => f.Input.ContainsFocus).Input;
        using var help = new TextDialog(Text + " help", HelpFor(control), openManual);
        help.ShowDialog(this);
        return true;
    }

    internal string HelpFor(Control? control) => fields.FirstOrDefault(f => f.Input == control).Help ?? fields[0].Help;
}
