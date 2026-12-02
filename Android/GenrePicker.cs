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
        var dialog = OpenPanel("Browse Genres", picker, genres, scroll: false);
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
        private readonly Java.Lang.Object[] sections;
        private readonly int[] positions;

        internal (string Name, bool Heading)[] Entries { get; }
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
            var groups = RadioGenres.Names.GroupBy(name => name[..1]).ToArray();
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
        }

        public Java.Lang.Object[] GetSections() => sections;
        public int GetPositionForSection(int sectionIndex) => positions[Math.Clamp(sectionIndex, 0, positions.Length - 1)];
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
