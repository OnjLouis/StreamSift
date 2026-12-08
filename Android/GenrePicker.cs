using Android.Views;
using Android.Widget;

namespace StreamSift.Mobile;

public sealed partial class MainActivity
{
    private void ShowGenres()
    {
        if (search != null) return;
        var choices = new GenreAdapter(this);
        var picker = new ListView(this) { Adapter = choices, FastScrollEnabled = true };
        var filter = new EditText(this) { Hint = "Filter genres" };
        filter.SetSingleLine(true);
        filter.TextChanged += (_, _) =>
        {
            choices.Filter(filter.Text ?? "");
            picker.SetSelection(0);
        };
        var empty = Text("No matching genres");
        empty.Gravity = GravityFlags.Center;
        var panel = PanelContent();
        panel.AddView(Button("FM Receivers", () => { }));
        panel.AddView(filter);
        panel.AddView(empty);
        panel.AddView(picker, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1));
        picker.EmptyView = empty;
        var dialog = OpenPanel("Genres and FM", panel, genres, scroll: false);
        if (panel.GetChildAt(0) is Button fmReceivers)
            fmReceivers.Click += (_, _) =>
            {
                dialog.Dismiss();
                ShowFmReceivers();
            };
        if (dialog.Window is { } window)
        {
            window.SetSoftInputMode(SoftInput.AdjustResize | SoftInput.StateAlwaysHidden);
            window.SetLayout(ViewGroup.LayoutParams.MatchParent, (int)(Resources!.DisplayMetrics!.HeightPixels * 0.85));
        }
        picker.ItemClick += (_, args) =>
        {
            if (choices.Entries[args.Position] is not { Heading: false } entry) return;
            dialog.Dismiss();
            _ = SearchFor(entry.Name);
        };
    }

    private sealed class GenreAdapter : BaseAdapter, ISectionIndexer
    {
        private readonly MainActivity activity;
        private Java.Lang.Object[] sections = [];
        private int[] positions = [];

        internal (string Name, bool Heading)[] Entries { get; private set; } = [];
        public override int Count => Entries.Length;
        public override bool AreAllItemsEnabled() => false;
        public override bool IsEnabled(int position) => !Entries[position].Heading;
        public override int ViewTypeCount => 2;
        public override int GetItemViewType(int position) => Entries[position].Heading ? 0 : 1;
        public override Java.Lang.Object GetItem(int position) => new Java.Lang.String(Entries[position].Name);
        public override long GetItemId(int position) => position;

        internal GenreAdapter(MainActivity activity)
        {
            this.activity = activity;
            Filter("");
        }

        internal void Filter(string query)
        {
            var groups = RadioGenres.FilterNames(query).GroupBy(name => name[..1]).ToArray();
            sections = new Java.Lang.Object[groups.Length];
            positions = new int[groups.Length];
            var entries = new List<(string Name, bool Heading)>();
            for (int i = 0; i < groups.Length; i++)
            {
                var group = groups[i];
                sections[i] = new Java.Lang.String(group.Key);
                positions[i] = entries.Count;
                entries.Add((group.Key, true));
                entries.AddRange(group.Select(name => (name, false)));
            }
            Entries = entries.ToArray();
            NotifyDataSetChanged();
        }

        public Java.Lang.Object[] GetSections() => sections;
        public int GetPositionForSection(int sectionIndex) => positions.Length == 0 ? 0 : positions[Math.Clamp(sectionIndex, 0, positions.Length - 1)];
        public int GetSectionForPosition(int position)
        {
            int found = Array.BinarySearch(positions, position);
            return found >= 0 ? found : Math.Max(0, ~found - 1);
        }

        public override View GetView(int position, View? convertView, ViewGroup? parent)
        {
            var entry = Entries[position];
            if (convertView is not TextView row)
            {
                row = activity.Text("");
                row.SetPadding(activity.Dp(20), activity.Dp(8), activity.Dp(20), activity.Dp(8));
                row.Gravity = GravityFlags.CenterVertical;
                row.SetMinimumHeight(activity.Dp(entry.Heading ? 36 : 48));
                if (entry.Heading) Heading(row);
            }
            row.Text = entry.Name;
            return row;
        }
    }
}
